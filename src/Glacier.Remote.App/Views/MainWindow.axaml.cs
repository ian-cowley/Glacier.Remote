using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Glacier.Remote.App.Models;
using Glacier.Remote.App.Services;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.App.Views;

public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<MachineEntry> _savedMachines = [];
    private readonly ObservableCollection<MachineEntry> _discoveredMachines = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _refreshTimer;

    public MainWindow()
    {
        InitializeComponent();

        SavedMachinesList.ItemsSource = _savedMachines;
        DiscoveredMachinesList.ItemsSource = _discoveredMachines;

        LocalMachineNameText.Text = Environment.MachineName;
        LocalPlatformText.Text = OperatingSystem.IsWindows()
            ? "Windows • DXGI + NVENC / D3D11VA"
            : "Linux • Wayland PipeWire + /dev/uinput";
        ConfigPathText.Text = MachineStore.MachinesFilePath;

        LoadSavedMachines();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _refreshTimer.Tick += (_, _) =>
        {
            RefreshHostServiceStatus();
            _ = ProbeSavedMachinesAsync();
        };

        Opened += (_, _) =>
        {
            RefreshHostServiceStatus();
            _ = ProbeSavedMachinesAsync();
            _ = Task.Run(() => RunLanDiscoveryLoopAsync(_cts.Token));
            _refreshTimer.Start();
        };

        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _cts.Cancel();
        };
    }

    private void LoadSavedMachines()
    {
        _savedMachines.Clear();
        var loaded = MachineStore.Load();
        foreach (var m in loaded)
        {
            _savedMachines.Add(m);
        }

        UpdateCounters();
    }

    private void PersistMachines()
    {
        MachineStore.Save(_savedMachines);
        UpdateCounters();
    }

    private void UpdateCounters()
    {
        SavedCountText.Text = _savedMachines.Count.ToString();
        OnlineCountText.Text = _savedMachines.Count(m => m.IsOnline).ToString();
        EmptySavedHint.IsVisible = _savedMachines.Count == 0;
        DiscoveryCountText.Text = $"({_discoveredMachines.Count})";
        EmptyDiscoveredHint.IsVisible = _discoveredMachines.Count == 0;
    }

    private void SetStatus(string msg)
    {
        StatusFooterText.Text = $"[{DateTime.Now:HH:mm:ss}] {msg}";
    }

    private void RefreshHostServiceStatus()
    {
        var st = HostServiceManager.GetStatus();
        HostBackendText.Text = st.BackendLabel;
        AutoStartCheck.IsChecked = st.IsAutoStartEnabled;

        if (st.IsRunning)
        {
            HostStatusText.Text = "● Running";
            HostStatusText.Foreground = Brush.Parse("#22C55E");
            HostStatusBadge.Background = Brush.Parse("#052E16");
            StartHostBtn.IsEnabled = false;
            StopHostBtn.IsEnabled = true;
        }
        else
        {
            HostStatusText.Text = "○ Stopped";
            HostStatusText.Foreground = Brush.Parse("#94A3B8");
            HostStatusBadge.Background = Brush.Parse("#1E293B");
            StartHostBtn.IsEnabled = true;
            StopHostBtn.IsEnabled = false;
        }
    }

    private async Task ProbeSavedMachinesAsync()
    {
        var snapshot = _savedMachines.ToList();
        var tasks = snapshot.Select(async m =>
        {
            bool online = await TcpPingAsync(m.Host, m.Port, 450);
            Dispatcher.UIThread.Post(() =>
            {
                m.IsOnline = online;
                if (online) m.LastSeen = DateTimeOffset.Now;
                UpdateCounters();
            });
        });

        await Task.WhenAll(tasks);
    }

    private static async Task<bool> TcpPingAsync(string host, int port, int timeoutMs)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RunLanDiscoveryLoopAsync(CancellationToken ct)
    {
        try
        {
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Bind(new IPEndPoint(IPAddress.Any, ProtocolConstants.DefaultDiscoveryPort));

            byte[] buf = new byte[256];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

            while (!ct.IsCancellationRequested)
            {
                var res = await udp.ReceiveFromAsync(buf, SocketFlags.None, remote, ct);
                if (res.RemoteEndPoint is IPEndPoint ipEp &&
                    DiscoveryCodec.TryReadBeacon(buf.AsSpan(0, res.ReceivedBytes), ipEp.Address, out var host))
                {
                    Dispatcher.UIThread.Post(() => HandleDiscoveredHost(host));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // UDP discovery port unavailable; manual machines still work cleanly.
        }
    }

    private void HandleDiscoveredHost(DiscoveredHost host)
    {
        string ip = host.Address.ToString();
        string res = $"{host.Width}x{host.Height}";
        string platform = host.Platform.ToString();

        // Update matching saved machine if present
        var saved = _savedMachines.FirstOrDefault(m =>
            string.Equals(m.Host, ip, StringComparison.OrdinalIgnoreCase) && m.Port == host.ControlPort);
        if (saved is not null)
        {
            saved.IsOnline = true;
            saved.Resolution = res;
            saved.Platform = platform;
            saved.LastSeen = DateTimeOffset.Now;

            var dup = _discoveredMachines.FirstOrDefault(d => d.Host == ip && d.Port == host.ControlPort);
            if (dup is not null) _discoveredMachines.Remove(dup);
            UpdateCounters();
            return;
        }

        // Otherwise add/update in Discovered list
        var existing = _discoveredMachines.FirstOrDefault(d => d.Host == ip && d.Port == host.ControlPort);
        if (existing is null)
        {
            _discoveredMachines.Add(new MachineEntry
            {
                Name = string.IsNullOrWhiteSpace(host.HostName) ? ip : host.HostName,
                Host = ip,
                Port = host.ControlPort,
                Platform = platform,
                Resolution = res,
                IsOnline = true,
                LastSeen = DateTimeOffset.Now
            });
        }
        else
        {
            existing.Name = string.IsNullOrWhiteSpace(host.HostName) ? ip : host.HostName;
            existing.Resolution = res;
            existing.Platform = platform;
            existing.IsOnline = true;
            existing.LastSeen = DateTimeOffset.Now;
        }

        UpdateCounters();
    }

    private async void OnAddMachineClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new MachineDialog();
        var result = await dialog.ShowDialog<MachineEntry?>(this);
        if (result is null) return;

        _savedMachines.Add(result);
        PersistMachines();
        SetStatus($"Saved machine '{result.Name}' ({result.EndpointText}).");
        _ = ProbeSavedMachinesAsync();
    }

    private async void OnEditMachineClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        var dialog = new MachineDialog(entry, isEdit: true);
        var result = await dialog.ShowDialog<MachineEntry?>(this);
        if (result is null) return;

        PersistMachines();
        SetStatus($"Updated '{entry.Name}'.");
        _ = ProbeSavedMachinesAsync();
    }

    private void OnDeleteMachineClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        _savedMachines.Remove(entry);
        PersistMachines();
        SetStatus($"Removed '{entry.Name}'.");
    }

    private void OnSaveDiscoveredClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        _discoveredMachines.Remove(entry);
        _savedMachines.Add(entry);
        PersistMachines();
        SetStatus($"Saved discovered host '{entry.Name}' ({entry.EndpointText}).");
    }

    private void OnConnectMachineClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        var (ok, msg) = ClientLauncher.LaunchSession(entry);
        SetStatus(ok ? msg : $"Error: {msg}");
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        RefreshHostServiceStatus();
        _ = ProbeSavedMachinesAsync();
        SetStatus("Refreshed machine & host service status.");
    }

    private async void OnStartHostClick(object? sender, RoutedEventArgs e)
    {
        StartHostBtn.IsEnabled = false;
        SetStatus("Starting local Glacier.Remote.Host service...");
        var (ok, msg) = await HostServiceManager.StartAsync();
        RefreshHostServiceStatus();
        SetStatus(ok ? msg : $"Error: {msg}");
    }

    private async void OnStopHostClick(object? sender, RoutedEventArgs e)
    {
        StopHostBtn.IsEnabled = false;
        SetStatus("Stopping local Glacier.Remote.Host service...");
        var (ok, msg) = await HostServiceManager.StopAsync();
        RefreshHostServiceStatus();
        SetStatus(ok ? msg : $"Error: {msg}");
    }

    private async void OnAutoStartToggled(object? sender, RoutedEventArgs e)
    {
        bool enable = AutoStartCheck.IsChecked == true;
        var (ok, msg) = await HostServiceManager.SetAutoStartAsync(enable);
        RefreshHostServiceStatus();
        SetStatus(ok ? msg : $"Error: {msg}");
    }
}
