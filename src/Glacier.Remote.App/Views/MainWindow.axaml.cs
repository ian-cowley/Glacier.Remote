using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Input;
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
    private readonly List<MachineEntry> _allSavedMachines = [];
    private readonly ObservableCollection<MachineEntry> _filteredSavedMachines = [];
    private readonly ObservableCollection<MachineEntry> _discoveredMachines = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _refreshTimer;
    private int _busyDepth;
    private bool _hostOpInFlight;
    private volatile bool _closed;

    public MainWindow()
    {
        InitializeComponent();

        SavedMachinesList.ItemsSource = _filteredSavedMachines;
        DiscoveredMachinesList.ItemsSource = _discoveredMachines;

        LocalMachineNameText.Text = Environment.MachineName;
        LocalPlatformText.Text = OperatingSystem.IsWindows()
            ? "Windows • DXGI + NVENC / D3D11VA"
            : "Linux • Wayland PipeWire / X11-SHM + /dev/uinput";
        ConfigPathText.Text = MachineStore.MachinesFilePath;

        LoadSavedMachines();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refreshTimer.Tick += (_, _) =>
        {
            ObserveTask(RefreshHostServiceStatusAsync(refreshAutoStart: false), "TimerHostStatus");
            ObserveTask(ProbeSavedMachinesAsync(showBusyBar: false), "TimerProbeMachines");
        };

        Opened += (_, _) =>
        {
            ObserveTask(LoadLocalIpAsync(), "LoadLocalIp");
            ObserveTask(RefreshHostServiceStatusAsync(refreshAutoStart: true), "StartupHostStatus");
            ObserveTask(ProbeSavedMachinesAsync(showBusyBar: true), "StartupProbeMachines");
            ObserveTask(Task.Run(() => RunLanDiscoveryLoopAsync(_cts.Token)), "LanDiscovery");
            _refreshTimer.Start();
            if (!string.IsNullOrWhiteSpace(MachineStore.LastLoadError))
            {
                SetStatus(MachineStore.LastLoadError);
            }
        };

        Closed += (_, _) =>
        {
            _closed = true;
            _refreshTimer.Stop();
            _cts.Cancel();
        };

        KeyDown += OnWindowKeyDown;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            SearchOrQuickConnectBox.Focus();
            SearchOrQuickConnectBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            OnRefreshClick(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchOrQuickConnectBox.Text))
        {
            SearchOrQuickConnectBox.Text = "";
            e.Handled = true;
        }
    }

    private void ObserveTask(Task task, string context)
    {
        _ = ObserveTaskCoreAsync(task, context);
    }

    private async Task ObserveTaskCoreAsync(Task task, string context)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MainWindow] Background task '{context}' failed: {ex}");
            Dispatcher.UIThread.Post(() => SetStatus($"Error ({context}): {ex.Message}"));
        }
    }

    private void RunSafeUiAction(Func<Task> action, string actionName) =>
        ObserveTask(RunSafeUiActionCoreAsync(action, actionName), actionName);

    private async Task RunSafeUiActionCoreAsync(Func<Task> action, string actionName)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MainWindow] UI action '{actionName}' failed: {ex}");
            SetStatus($"Error ({actionName}): {ex.Message}");
        }
    }

    private async Task LoadLocalIpAsync()
    {
        string ip = await Task.Run(HostServiceManager.GetLocalLanIp);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed) LocalIpText.Text = ip;
        });
    }

    private void BeginGlobalBusy()
    {
        _busyDepth++;
        GlobalBusyBar.IsVisible = true;
    }

    private void EndGlobalBusy()
    {
        _busyDepth = Math.Max(0, _busyDepth - 1);
        GlobalBusyBar.IsVisible = _busyDepth > 0;
    }

    internal void LoadSavedMachines()
    {
        _allSavedMachines.Clear();
        _allSavedMachines.AddRange(MachineStore.Load());
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = (SearchOrQuickConnectBox?.Text ?? "").Trim();
        _filteredSavedMachines.Clear();

        foreach (var m in _allSavedMachines)
        {
            if (string.IsNullOrEmpty(q) ||
                m.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Platform.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Notes.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _filteredSavedMachines.Add(m);
            }
        }

        UpdateCounters();
    }

    private void PersistMachines()
    {
        var snapshot = _allSavedMachines.ToList();
        ObserveTask(Task.Run(() => MachineStore.Save(snapshot)), "SaveMachines");
        ApplyFilter();
    }

    private void UpdateCounters()
    {
        if (_closed) return;
        SavedCountText.Text = _allSavedMachines.Count.ToString();
        OnlineCountText.Text = _allSavedMachines.Count(m => m.IsOnline).ToString();
        EmptySavedHint.IsVisible = _filteredSavedMachines.Count == 0;
        DiscoveryCountText.Text = $"({_discoveredMachines.Count})";
        EmptyDiscoveredHint.IsVisible = _discoveredMachines.Count == 0;
    }

    private void SetStatus(string msg)
    {
        if (_closed) return;
        StatusFooterText.Text = $"[{DateTime.Now:HH:mm:ss}] {msg}";
    }

    private async Task RefreshHostServiceStatusAsync(bool refreshAutoStart)
    {
        if (_hostOpInFlight || _closed) return;

        var st = await HostServiceManager.GetStatusAsync(refreshAutoStart);
        ApplyHostStatusToUi(st);
    }

    internal void ApplyHostStatusToUi(HostServiceStatus st)
    {
        if (_closed) return;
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

    internal async Task ProbeSavedMachinesAsync(bool showBusyBar)
    {
        var snapshot = _allSavedMachines.ToList();
        if (snapshot.Count == 0) return;

        if (showBusyBar) BeginGlobalBusy();
        try
        {
            var tasks = snapshot.Select(async m =>
            {
                var (online, latencyMs) = await TcpPingAsync(m.Host, m.Port, 450);
                Dispatcher.UIThread.Post(() =>
                {
                    m.IsOnline = online;
                    m.LatencyMs = online ? latencyMs : null;
                    if (online) m.LastSeen = DateTimeOffset.Now;
                    UpdateCounters();
                });
            });

            await Task.WhenAll(tasks);
        }
        finally
        {
            if (showBusyBar) EndGlobalBusy();
        }
    }

    private static async Task<(bool Online, double LatencyMs)> TcpPingAsync(string host, int port, int timeoutMs)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            long start = Stopwatch.GetTimestamp();
            await tcp.ConnectAsync(host, port, cts.Token);
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            return (true, ms);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return (false, 0);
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
        catch (OperationCanceledException)
        {
        }
        catch (SocketException ex)
        {
            Trace.WriteLine($"[MainWindow] LAN discovery listener stopped ({ex.SocketErrorCode}): {ex.Message}");
        }
    }

    internal void HandleDiscoveredHost(DiscoveredHost host)
    {
        string ip = host.Address.ToString();
        string res = $"{host.Width}x{host.Height}";
        string platform = host.Platform.ToString();

        var saved = _allSavedMachines.FirstOrDefault(m =>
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

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnQuickConnectKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnQuickConnectClick(sender, e);
        }
    }

    private void OnQuickConnectClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        string raw = (SearchOrQuickConnectBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        if (_filteredSavedMachines.Count == 1 && !IPAddress.TryParse(raw, out _))
        {
            await ConnectToMachineAsync(_filteredSavedMachines[0]);
            return;
        }

        string host = raw;
        int port = ProtocolConstants.DefaultControlPort;
        int colon = raw.LastIndexOf(':');
        if (colon >= 0)
        {
            string portPart = raw[(colon + 1)..];
            if (!int.TryParse(portPart, out int parsedPort) || parsedPort < 1 || parsedPort > 65535)
            {
                SetStatus("Error: Invalid TCP port in Quick Connect target (must be 1..65535).");
                return;
            }
            host = raw[..colon].Trim();
            port = parsedPort;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            SetStatus("Error: Host address is required for Quick Connect.");
            return;
        }

        var adhoc = new MachineEntry { Name = host, Host = host, Port = port };
        await ConnectToMachineAsync(adhoc);
    }, "QuickConnect");

    private void OnCopyLocalIpClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        string ip = LocalIpText.Text ?? "";
        if (string.IsNullOrWhiteSpace(ip)) return;
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(ip);
            SetStatus($"Copied local LAN IP ({ip}) to clipboard.");
        }
    }, "CopyLocalIp");

    private void OnAddMachineClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        var dialog = new MachineDialog();
        var result = await dialog.ShowDialog<MachineEntry?>(this);
        if (result is null) return;

        bool inserted = MachineStore.Upsert(_allSavedMachines, result);
        PersistMachines();
        SetStatus(inserted
            ? $"Saved machine '{result.Name}' ({result.EndpointText})."
            : $"Updated existing machine '{result.Name}' ({result.EndpointText}).");
        ObserveTask(ProbeSavedMachinesAsync(showBusyBar: true), "ProbeAfterAdd");
    }, "AddMachine");

    private void OnEditMachineClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        var dialog = new MachineDialog(entry, isEdit: true);
        var result = await dialog.ShowDialog<MachineEntry?>(this);
        if (result is null) return;

        PersistMachines();
        SetStatus($"Updated '{entry.Name}'.");
        ObserveTask(ProbeSavedMachinesAsync(showBusyBar: true), "ProbeAfterEdit");
    }, "EditMachine");

    private void OnDeleteMachineClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        if (!MachineStore.RemoveById(_allSavedMachines, entry.Id))
        {
            _allSavedMachines.Remove(entry);
        }
        PersistMachines();
        SetStatus($"Removed '{entry.Name}'.");
    }

    private void OnSaveDiscoveredClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        _discoveredMachines.Remove(entry);
        MachineStore.Upsert(_allSavedMachines, entry);
        PersistMachines();
        SetStatus($"Saved discovered host '{entry.Name}' ({entry.EndpointText}).");
    }

    private void OnConnectMachineClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (sender is not Button { Tag: MachineEntry entry }) return;
        await ConnectToMachineAsync(entry);
    }, "ConnectMachine");

    private void OnMachineCardDoubleTapped(object? sender, TappedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (sender is not Border { Tag: MachineEntry entry }) return;
        await ConnectToMachineAsync(entry);
    }, "DoubleTapConnect");

    private async Task ConnectToMachineAsync(MachineEntry entry)
    {
        if (entry.IsConnecting) return;

        entry.IsConnecting = true;
        BeginGlobalBusy();
        SetStatus($"Connecting to '{entry.Name}' ({entry.EndpointText})...");
        try
        {
            var (ok, msg) = await ClientLauncher.LaunchSessionAsync(entry);
            SetStatus(ok ? msg : $"Error: {msg}");
        }
        finally
        {
            entry.IsConnecting = false;
            EndGlobalBusy();
        }
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        RefreshBtn.IsEnabled = false;
        SetStatus("Probing LAN machines & host service...");
        try
        {
            await Task.WhenAll(
                RefreshHostServiceStatusAsync(refreshAutoStart: true),
                ProbeSavedMachinesAsync(showBusyBar: true));
            SetStatus("Status refreshed.");
        }
        finally
        {
            RefreshBtn.IsEnabled = true;
        }
    }, "RefreshStatus");

    private void OnStartHostClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (_hostOpInFlight) return;
        _hostOpInFlight = true;
        StartHostBtn.IsEnabled = false;
        StopHostBtn.IsEnabled = false;
        HostActionProgress.IsVisible = true;
        SetStatus("Starting local Glacier.Remote.Host service...");
        try
        {
            var (ok, msg) = await HostServiceManager.StartAsync();
            var st = await HostServiceManager.GetStatusAsync(refreshAutoStart: false);
            ApplyHostStatusToUi(st);
            SetStatus(ok ? msg : $"Error: {msg}");
        }
        finally
        {
            HostActionProgress.IsVisible = false;
            _hostOpInFlight = false;
        }
    }, "StartHost");

    private void OnStopHostClick(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (_hostOpInFlight) return;
        _hostOpInFlight = true;
        StartHostBtn.IsEnabled = false;
        StopHostBtn.IsEnabled = false;
        HostActionProgress.IsVisible = true;
        SetStatus("Stopping local Glacier.Remote.Host service...");
        try
        {
            var (ok, msg) = await HostServiceManager.StopAsync();
            var st = await HostServiceManager.GetStatusAsync(refreshAutoStart: false);
            ApplyHostStatusToUi(st);
            SetStatus(ok ? msg : $"Error: {msg}");
        }
        finally
        {
            HostActionProgress.IsVisible = false;
            _hostOpInFlight = false;
        }
    }, "StopHost");

    private void OnAutoStartToggled(object? sender, RoutedEventArgs e) => RunSafeUiAction(async () =>
    {
        if (_hostOpInFlight) return;
        _hostOpInFlight = true;
        AutoStartCheck.IsEnabled = false;
        HostActionProgress.IsVisible = true;
        bool enable = AutoStartCheck.IsChecked == true;
        try
        {
            var (ok, msg) = await HostServiceManager.SetAutoStartAsync(enable);
            var st = await HostServiceManager.GetStatusAsync(refreshAutoStart: true);
            ApplyHostStatusToUi(st);
            SetStatus(ok ? msg : $"Error: {msg}");
        }
        finally
        {
            HostActionProgress.IsVisible = false;
            AutoStartCheck.IsEnabled = true;
            _hostOpInFlight = false;
        }
    }, "ToggleAutoStart");
}
