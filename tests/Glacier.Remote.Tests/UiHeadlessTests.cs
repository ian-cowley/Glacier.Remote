using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glacier.Remote.App.Models;
using Glacier.Remote.App.Services;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;
using Glacier.Remote.App.Views;
using Xunit;

namespace Glacier.Remote.Tests;

public sealed class UiHeadlessTests
{
    private static string PrepareIsolatedConfigDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"glacier_ui_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", dir);
        return dir;
    }

    private static void RestoreConfigDir(string tempDir)
    {
        Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", TestAppBuilder.TestConfigDirectory);
        try
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private static void AssertVisibleControlBoundsValid(Control root)
    {
        foreach (var visual in root.GetVisualDescendants().OfType<Control>())
        {
            if (!visual.IsVisible) continue;
            // ProgressBar / zero-margin spacers may have small height (e.g. 2px), but never NaN or negative.
            Assert.False(double.IsNaN(visual.Bounds.Width), $"NaN width on {visual.GetType().Name} ({visual.Name})");
            Assert.False(double.IsNaN(visual.Bounds.Height), $"NaN height on {visual.GetType().Name} ({visual.Name})");
            Assert.True(visual.Bounds.Width >= 0, $"Negative width on {visual.GetType().Name} ({visual.Name})");
            Assert.True(visual.Bounds.Height >= 0, $"Negative height on {visual.GetType().Name} ({visual.Name})");

            if (visual is Button or TextBox or ComboBox or CheckBox)
            {
                Assert.True(visual.Bounds.Width > 0, $"Collapsed interactive control width on {visual.GetType().Name} ({visual.Name})");
                Assert.True(visual.Bounds.Height > 0, $"Collapsed interactive control height on {visual.GetType().Name} ({visual.Name})");
            }
        }
    }

    [AvaloniaFact]
    public void MainWindow_MountAndMachineListBinding_ValidatesLayoutBounds()
    {
        string tempDir = PrepareIsolatedConfigDir();
        try
        {
            MachineStore.Save([
                new MachineEntry { Id = "m1", Name = "Fedora Workstation", Host = "192.168.1.50", Port = 47891, Platform = "Linux", Notes = "Primary GPU" },
                new MachineEntry { Id = "m2", Name = "Windows Studio", Host = "192.168.1.60", Port = 47891, Platform = "Windows", ViewOnly = true }
            ]);

            var window = new MainWindow();
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.True(window.IsVisible);
                Assert.Equal("2", window.SavedCountText.Text);
                Assert.Equal("0", window.OnlineCountText.Text);
                Assert.False(window.EmptySavedHint.IsVisible);
                Assert.Equal(2, window.SavedMachinesList.ItemCount);
                Assert.Equal(MachineStore.MachinesFilePath, window.ConfigPathText.Text);
                Assert.True(window.Bounds.Width >= 860);
                Assert.True(window.Bounds.Height >= 560);

                AssertVisibleControlBoundsValid(window);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            RestoreConfigDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_SearchFilter_KeyboardShortcuts_AndProbeStatus_Work()
    {
        string tempDir = PrepareIsolatedConfigDir();
        string? origPsk = Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);
        Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, "");
        using var tcpProbeListener = new TcpListener(IPAddress.Loopback, 0);
        tcpProbeListener.Start();
        int probePort = ((IPEndPoint)tcpProbeListener.LocalEndpoint).Port;

        try
        {
            var m1 = new MachineEntry { Id = "m1", Name = "Alpha Node", Host = "127.0.0.1", Port = probePort, Platform = "Linux", Notes = "Dev box" };
            var m2 = new MachineEntry { Id = "m2", Name = "Beta Box", Host = "192.0.2.99", Port = 47899, Platform = "Windows", Notes = "Offline target" };
            MachineStore.Save([m1, m2]);

            var window = new MainWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Probe reaches loopback listener -> first saved machine goes online
                await window.ProbeSavedMachinesAsync(showBusyBar: true);
                Dispatcher.UIThread.RunJobs();
                var loadedMachines = window.SavedMachinesList.Items.Cast<MachineEntry>().ToList();
                Assert.Equal("1", window.OnlineCountText.Text);
                Assert.True(loadedMachines[0].IsOnline);
                Assert.False(loadedMachines[1].IsOnline);

                // Filter by Notes & Platform
                window.SearchOrQuickConnectBox.Text = "Dev box";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, window.SavedMachinesList.ItemCount);
                Assert.False(window.EmptySavedHint.IsVisible);

                // Non-matching filter shows EmptySavedHint
                window.SearchOrQuickConnectBox.Text = "no-such-machine";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, window.SavedMachinesList.ItemCount);
                Assert.True(window.EmptySavedHint.IsVisible);

                // Escape clears filter and restores all items
                window.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", window.SearchOrQuickConnectBox.Text);
                Assert.Equal(2, window.SavedMachinesList.ItemCount);

                // Ctrl+F focuses search box
                window.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F,
                    KeyModifiers = KeyModifiers.Control,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.SearchOrQuickConnectBox.IsFocused);

                // F5 refresh executes cleanly
                window.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.F5,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();

                // Quick Connect rejects invalid port cleanly, empty host, and bare IP
                window.SearchOrQuickConnectBox.Text = "127.0.0.1:99999";
                window.QuickConnectBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Invalid TCP port", window.StatusFooterText.Text, StringComparison.OrdinalIgnoreCase);

                window.SearchOrQuickConnectBox.Text = ":47891";
                window.QuickConnectBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Host address is required", window.StatusFooterText.Text, StringComparison.OrdinalIgnoreCase);

                window.SearchOrQuickConnectBox.Text = "127.0.0.1:47891";
                window.QuickConnectBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Pre-shared key", window.StatusFooterText.Text, StringComparison.OrdinalIgnoreCase);

                // Host status UI transitions (Running vs Stopped)
                window.ApplyHostStatusToUi(new HostServiceStatus(true, true, "Test Service", "host.exe"));
                Assert.Equal("● Running", window.HostStatusText.Text);
                Assert.False(window.StartHostBtn.IsEnabled);
                Assert.True(window.StopHostBtn.IsEnabled);
                Assert.True(window.AutoStartCheck.IsChecked == true);

                window.ApplyHostStatusToUi(new HostServiceStatus(false, false, "Test Service", null));
                Assert.Equal("○ Stopped", window.HostStatusText.Text);
                Assert.True(window.StartHostBtn.IsEnabled);
                Assert.False(window.StopHostBtn.IsEnabled);
                Assert.True(window.AutoStartCheck.IsChecked == false);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, origPsk);
            RestoreConfigDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_DiscoveredHostSave_AndDeleteMachine_UpdateListAndPersist()
    {
        string tempDir = PrepareIsolatedConfigDir();
        try
        {
            var window = new MainWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.Equal("(0)", window.DiscoveryCountText.Text);
                Assert.True(window.EmptyDiscoveredHint.IsVisible);

                var host = new DiscoveredHost(IPAddress.Parse("192.168.1.77"), 47891, 47892, 2560, 1440, HostPlatform.Linux, "DEV-LINUX");
                window.HandleDiscoveredHost(host);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("(1)", window.DiscoveryCountText.Text);
                Assert.False(window.EmptyDiscoveredHint.IsVisible);
                Assert.Equal(1, window.DiscoveredMachinesList.ItemCount);

                // Update existing discovered host in place
                window.HandleDiscoveredHost(host with { Width = 3840, Height = 2160 });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("(1)", window.DiscoveryCountText.Text);

                // Click '+ Save' inside DiscoveredMachinesList item template
                var saveDiscoveredBtn = window.DiscoveredMachinesList
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(b.Content as string, "+ Save", StringComparison.Ordinal));
                saveDiscoveredBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("(0)", window.DiscoveryCountText.Text);
                Assert.Equal("1", window.SavedCountText.Text);
                Assert.Equal(1, window.SavedMachinesList.ItemCount);

                // Re-announcing saved host updates saved machine instead of duplicating in Discovered
                window.HandleDiscoveredHost(host with { Width = 1920, Height = 1080 });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("(0)", window.DiscoveryCountText.Text);
                Assert.Equal("1", window.OnlineCountText.Text);

                // Delete the saved machine via card Delete button
                var deleteBtn = window.SavedMachinesList
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(Avalonia.Automation.AutomationProperties.GetName(b), "Delete machine", StringComparison.Ordinal));
                deleteBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("0", window.SavedCountText.Text);
                Assert.True(window.EmptySavedHint.IsVisible);

                // Allow async SaveMachines background task to complete before temp dir cleanup
                await Task.Delay(150);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            RestoreConfigDir(tempDir);
        }
    }

    [AvaloniaFact]
    public void MachineDialog_AddValidationSubmission_AndEditEscapeDismissal()
    {
        // 1. Add mode validation & valid submission
        var addDialog = new MachineDialog();
        MachineEntry? addResult = null;
        bool addClosed = false;
        addDialog.Closed += (_, _) => addClosed = true;
        addDialog.Show();
        addDialog.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        try
        {
            AssertVisibleControlBoundsValid(addDialog);
            Assert.Equal("Add Remote Machine", addDialog.Title);

            // Empty host -> fails validation and stays open
            addDialog.HostBox.Text = "   ";
            addDialog.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(addClosed);
            Assert.True(addDialog.ValidationErrorText.IsVisible);

            // Host with whitespace -> fails validation
            addDialog.HostBox.Text = "192.168.1.10 bad";
            addDialog.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(addClosed);
            Assert.Contains("whitespace", addDialog.ValidationErrorText.Text!, StringComparison.OrdinalIgnoreCase);

            // Invalid TCP port -> fails validation
            addDialog.HostBox.Text = "192.168.1.88";
            addDialog.PortBox.Text = "70000";
            addDialog.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.False(addClosed);
            Assert.Contains("65535", addDialog.ValidationErrorText.Text!, StringComparison.Ordinal);

            // Valid entry -> closes and populates MachineEntry
            addDialog.NameBox.Text = "Render Node";
            addDialog.PortBox.Text = "47895";
            addDialog.PlatformBox.SelectedIndex = 1; // Windows
            addDialog.ViewOnlyCheck.IsChecked = true;
            addDialog.PskBox.Text = "dialog-secret";
            addDialog.NotesBox.Text = "Basement rack";

            // Capture result via ShowDialog pattern or inspect bound entry passed in constructor
            var captured = new MachineEntry();
            var addDialogWithEntry = new MachineDialog(captured, isEdit: false);
            addDialogWithEntry.Show();
            addDialogWithEntry.NameBox.Text = "Render Node";
            addDialogWithEntry.HostBox.Text = "192.168.1.88";
            addDialogWithEntry.PortBox.Text = "47895";
            addDialogWithEntry.PlatformBox.SelectedIndex = 1;
            addDialogWithEntry.ViewOnlyCheck.IsChecked = true;
            addDialogWithEntry.PskBox.Text = "dialog-secret";
            addDialogWithEntry.NotesBox.Text = "Basement rack";
            addDialogWithEntry.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            addResult = captured;

            Assert.Equal("Render Node", addResult.Name);
            Assert.Equal("192.168.1.88", addResult.Host);
            Assert.Equal(47895, addResult.Port);
            Assert.Equal("Windows", addResult.Platform);
            Assert.True(addResult.ViewOnly);
            Assert.Equal("dialog-secret", addResult.Psk);
            Assert.Equal("Basement rack", addResult.Notes);
        }
        finally
        {
            if (addDialog.IsVisible) addDialog.Close();
            Dispatcher.UIThread.RunJobs();
        }

        // 2. Edit mode pre-population & Escape key dismissal without mutating original entry
        var existing = new MachineEntry
        {
            Name = "Original Name",
            Host = "10.1.2.3",
            Port = 47891,
            Platform = "Windows",
            ViewOnly = false,
            Psk = "original-psk",
            Notes = "Original notes"
        };

        var editDialog = new MachineDialog(existing, isEdit: true);
        bool editClosed = false;
        editDialog.Closed += (_, _) => editClosed = true;
        editDialog.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Edit Remote Machine", editDialog.Title);
        Assert.Equal(1, editDialog.PlatformBox.SelectedIndex);
        Assert.Equal("Original Name", editDialog.NameBox.Text);

        // Mutate inputs then press Escape -> closes without modifying existing
        editDialog.NameBox.Text = "Changed Name";
        editDialog.HostBox.Text = "10.9.9.9";
        editDialog.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Escape,
            Route = RoutingStrategies.Bubble
        });
        Dispatcher.UIThread.RunJobs();

        Assert.True(editClosed);
        Assert.Equal("Original Name", existing.Name);
        Assert.Equal("10.1.2.3", existing.Host);
    }

    [AvaloniaFact]
    public async Task MainWindow_AddAndEditDialogFlow_AndCopyIp_UpdateUiAndSubtitleLive()
    {
        string tempDir = PrepareIsolatedConfigDir();
        try
        {
            var window = new MainWindow();
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            try
            {
                // Click Add Machine -> opens owned MachineDialog -> submit new machine
                window.AddMachineBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var addDlg = Assert.Single(window.OwnedWindows.OfType<MachineDialog>());
                addDlg.NameBox.Text = "Headless Added";
                addDlg.HostBox.Text = "192.168.1.120";
                addDlg.PortBox.Text = "47891";
                addDlg.PlatformBox.SelectedIndex = 0; // Linux
                addDlg.NotesBox.Text = "Added in UI";
                addDlg.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("1", window.SavedCountText.Text);
                Assert.Equal(1, window.SavedMachinesList.ItemCount);
                Assert.Contains("Saved machine 'Headless Added'", window.StatusFooterText.Text, StringComparison.Ordinal);

                // Click Edit button on the rendered card -> modify Platform/Host/Port/ViewOnly -> verify SubtitleText updates live
                var editBtn = window.SavedMachinesList
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(Avalonia.Automation.AutomationProperties.GetName(b), "Edit machine", StringComparison.Ordinal));
                editBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var editDlg = Assert.Single(window.OwnedWindows.OfType<MachineDialog>());
                editDlg.PlatformBox.SelectedIndex = 1; // Windows
                editDlg.PortBox.Text = "47899";
                editDlg.ViewOnlyCheck.IsChecked = true;
                editDlg.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var cardTexts = window.SavedMachinesList
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(tb => tb.Text)
                    .ToList();
                Assert.Contains(cardTexts, t => t is not null && t.Contains("47899") && t.Contains("Windows") && t.Contains("View-Only"));

                // Copy LAN IP button updates footer status cleanly
                window.CopyLocalIpBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();

                // Allow background PersistMachines task to settle
                await Task.Delay(150);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            RestoreConfigDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task CrossPlatformViewerWindow_MissingPsk_ShowsOverlay_AndEscapeDismisses()
    {
        string? origPsk = Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);
        Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, "");
        try
        {
            var machine = new MachineEntry { Name = "MissingPskHost", Host = "127.0.0.1", Port = 47891 };
            var viewer = new CrossPlatformViewerWindow(machine);
            bool closed = false;
            viewer.Closed += (_, _) => closed = true;
            viewer.Show();
            viewer.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            try
            {
                AssertVisibleControlBoundsValid(viewer);
                for (int i = 0; i < 40 && !viewer.StatusOverlay.Text!.Contains("Pre-shared key", StringComparison.OrdinalIgnoreCase); i++)
                {
                    await Task.Delay(25);
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.True(viewer.StatusOverlay.IsVisible);
                Assert.Contains("Pre-shared key", viewer.StatusOverlay.Text!, StringComparison.OrdinalIgnoreCase);

                // Escape dismisses viewer when disconnected
                viewer.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();
                Assert.True(closed);
            }
            finally
            {
                if (!closed) viewer.Close();
                Dispatcher.UIThread.RunJobs();
            }

            // Also verify key scan-code mapping coverage
            Assert.Equal((ushort)0x01, CrossPlatformViewerWindow.MapAvaloniaKeyToScanCode(Key.Escape).ScanCode);
            Assert.Equal(((ushort)0x48, true), CrossPlatformViewerWindow.MapAvaloniaKeyToScanCode(Key.Up));
            Assert.Equal(((ushort)0x00, false), CrossPlatformViewerWindow.MapAvaloniaKeyToScanCode(Key.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, origPsk);
        }
    }

    [AvaloniaFact]
    public async Task CrossPlatformViewerWindow_LoopbackTlsAeadSession_RendersFrameAndForwardsInput()
    {
        const string psk = "viewer-loopback-test-psk-2026";
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        byte[] certSha256 = RemoteAuthCrypto.ComputeCertificateSha256(cert);
        using var hostAuth = RemoteAuthCrypto.CreateHostAuthContext(psk);

        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        using var hostUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        hostUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ushort hostUdpPort = (ushort)((IPEndPoint)hostUdp.LocalEndPoint!).Port;

        var receivedPackets = new List<PacketType>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var serverTask = Task.Run(async () =>
        {
            Socket srvSock = await tcpListener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(srvSock, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, srvSock);
            using RemoteSessionKeys keys = await RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, hostAuth, cts.Token);
            var (_, req) = await ctrl.ReceiveExactAsync<HandshakeRequestPayload>(PacketType.HandshakeRequest, cts.Token);

            const int w = 64, h = 64;
            await ctrl.SendAsync(PacketType.HandshakeResponse, new HandshakeResponsePayload
            {
                Version = ProtocolConstants.Version,
                HostUdpPort = hostUdpPort,
                Width = w,
                Height = h,
                RefreshRateHz = 60,
                Codec = VideoCodecId.SimdXorLz4,
                DownscaleFactor = 1,
                MonitorCount = 1,
                ActiveMonitorIndex = 0
            }, cancellationToken: cts.Token);

            using var encoder = new SimdXorLz4Encoder();
            using var slicer = new UdpVideoSlicer(keys.AesKey, keys.NonceSalt);
            byte[] rawFrame = new byte[w * h * 4];
            Array.Fill(rawFrame, (byte)0x7F);
            byte[] encBuf = new byte[encoder.GetMaxEncodedSize(w, h)];
            var enc = encoder.Encode(rawFrame, w, h, forceKeyFrame: true, encBuf);
            slicer.SendFrame(hostUdp, new IPEndPoint(IPAddress.Loopback, req.ClientUdpPort), 1, encBuf.AsSpan(0, enc.BytesWritten), w, h, enc.Flags, enc.Codec, 1);

            // Send frame 3 skipping frame 2 to exercise NeedsIdrRequest -> RequestIdr path
            var enc3 = encoder.Encode(rawFrame, w, h, forceKeyFrame: false, encBuf);
            slicer.SendFrame(hostUdp, new IPEndPoint(IPAddress.Loopback, req.ClientUdpPort), 3, encBuf.AsSpan(0, enc3.BytesWritten), w, h, enc3.Flags, enc3.Codec, 2);

            await ctrl.SendAsync(PacketType.MonitorSwitched, new MonitorSwitchedPayload
            {
                ActiveMonitorIndex = 0,
                MonitorCount = 1,
                Width = 96,
                Height = 48
            }, cancellationToken: cts.Token);

            await ctrl.ReadLoopAsync((hdr, payload) =>
            {
                lock (receivedPackets) { receivedPackets.Add(hdr.Type); }
                if (hdr.Type == PacketType.Ping && PacketCodec.TryReadPayload<PingPayload>(payload, out var ping))
                {
                    _ = ctrl.SendAsync(PacketType.Pong, ping, hdr.TimestampTicks, cts.Token);
                }
            }, cts.Token);
        }, cts.Token);

        var machine = new MachineEntry
        {
            Name = "Loopback Host",
            Host = "127.0.0.1",
            Port = tcpPort,
            Psk = psk,
            ViewOnly = false
        };

        var viewer = new CrossPlatformViewerWindow(machine);
        viewer.Show();
        viewer.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        try
        {
            for (int i = 0; i < 120 && viewer.StatusOverlay.IsVisible; i++)
            {
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.False(viewer.StatusOverlay.IsVisible);
            Assert.IsType<WriteableBitmap>(viewer.FrameImage.Source);

            // Dispatch pointer and keyboard input events to verify forwarding
            var pointer = new Pointer(1, PointerType.Mouse, true);
            viewer.FrameImage.RaiseEvent(new PointerEventArgs(
                InputElement.PointerMovedEvent,
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None));
            viewer.FrameImage.RaiseEvent(new PointerPressedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None));
            viewer.FrameImage.RaiseEvent(new PointerReleasedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                KeyModifiers.None,
                MouseButton.Left));
            viewer.FrameImage.RaiseEvent(new PointerPressedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None));
            viewer.FrameImage.RaiseEvent(new PointerReleasedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.RightButtonReleased),
                KeyModifiers.None,
                MouseButton.Right));
            viewer.FrameImage.RaiseEvent(new PointerPressedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed),
                KeyModifiers.None));
            viewer.FrameImage.RaiseEvent(new PointerReleasedEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.MiddleButtonReleased),
                KeyModifiers.None,
                MouseButton.Middle));
            viewer.FrameImage.RaiseEvent(new PointerWheelEventArgs(
                viewer.FrameImage,
                pointer,
                viewer,
                new Point(10, 10),
                0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                KeyModifiers.None,
                new Vector(0, 1)));
            viewer.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.A,
                Route = RoutingStrategies.Bubble
            });
            viewer.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.A,
                Route = RoutingStrategies.Bubble
            });
            Dispatcher.UIThread.RunJobs();

            for (int i = 0; i < 40; i++)
            {
                int count;
                lock (receivedPackets) { count = receivedPackets.Count; }
                if (count >= 4) break;
                await Task.Delay(30);
            }

            lock (receivedPackets)
            {
                Assert.Contains(PacketType.MouseMove, receivedPackets);
                Assert.Contains(PacketType.MouseButton, receivedPackets);
                Assert.Contains(PacketType.MouseWheel, receivedPackets);
                Assert.Contains(PacketType.KeyEvent, receivedPackets);
            }
        }
        finally
        {
            cts.Cancel();
            viewer.Close();
            Dispatcher.UIThread.RunJobs();
            try { await serverTask; } catch { }
        }
    }

    [AvaloniaFact]
    public async Task CrossPlatformViewerWindow_UnsupportedCodec_ShowsOverlay_AndAllScanCodesMap()
    {
        const string psk = "viewer-h264-unsupported-psk";
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        using var hostAuth = RemoteAuthCrypto.CreateHostAuthContext(psk);
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var srvTask = Task.Run(async () =>
        {
            Socket s = await tcpListener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, s);
            using var keys = await RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, hostAuth, cts.Token);
            _ = await ctrl.ReceiveExactAsync<HandshakeRequestPayload>(PacketType.HandshakeRequest, cts.Token);
            await ctrl.SendAsync(PacketType.HandshakeResponse, new HandshakeResponsePayload
            {
                Version = ProtocolConstants.Version,
                HostUdpPort = 47892,
                Width = 1280,
                Height = 720,
                RefreshRateHz = 60,
                Codec = VideoCodecId.H264
            }, cancellationToken: cts.Token);
        }, cts.Token);

        var viewer = new CrossPlatformViewerWindow(new MachineEntry
        {
            Name = "H264 Host",
            Host = "127.0.0.1",
            Port = tcpPort,
            Psk = psk,
            ViewOnly = true
        });
        viewer.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            for (int i = 0; i < 120 && !viewer.StatusOverlay.Text!.Contains("Unsupported codec", StringComparison.OrdinalIgnoreCase); i++)
            {
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.True(viewer.StatusOverlay.IsVisible);
            Assert.Contains("Unsupported codec", viewer.StatusOverlay.Text!, StringComparison.OrdinalIgnoreCase);

            // Verify comprehensive key scan-code map coverage
            Key[] keys =
            [
                Key.Escape, Key.D1, Key.D2, Key.D3, Key.D4, Key.D5, Key.D6, Key.D7, Key.D8, Key.D9, Key.D0,
                Key.OemMinus, Key.OemPlus, Key.Back, Key.Tab,
                Key.Q, Key.W, Key.E, Key.R, Key.T, Key.Y, Key.U, Key.I, Key.O, Key.P, Key.OemOpenBrackets, Key.OemCloseBrackets,
                Key.Enter, Key.LeftCtrl, Key.A, Key.S, Key.D, Key.F, Key.G, Key.H, Key.J, Key.K, Key.L,
                Key.OemSemicolon, Key.OemQuotes, Key.OemTilde, Key.LeftShift, Key.OemBackslash,
                Key.Z, Key.X, Key.C, Key.V, Key.B, Key.N, Key.M, Key.OemComma, Key.OemPeriod, Key.OemQuestion,
                Key.RightShift, Key.LeftAlt, Key.Space, Key.CapsLock,
                Key.Up, Key.Down, Key.Left, Key.Right, Key.Delete, Key.Home, Key.End, Key.PageUp, Key.PageDown, Key.Insert,
                Key.RightCtrl, Key.RightAlt, Key.LWin
            ];
            foreach (var k in keys)
            {
                Assert.NotEqual((ushort)0, CrossPlatformViewerWindow.MapAvaloniaKeyToScanCode(k).ScanCode);
            }
        }
        finally
        {
            cts.Cancel();
            viewer.Close();
            Dispatcher.UIThread.RunJobs();
            try { await srvTask; } catch { }
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_CorruptConfig_ConnectMissingPsk_AndStopHost_HandleCleanly()
    {
        string tempDir = PrepareIsolatedConfigDir();
        string? origPsk = Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);
        Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, "");
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "machines.json"), "{corrupt!");
            var window = new MainWindow();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            try
            {
                // LastLoadError surfaced in status footer on Opened
                Assert.Contains("unreadable", window.StatusFooterText.Text!, StringComparison.OrdinalIgnoreCase);

                // Seed a machine without PSK and verify Connect button + QuickConnect + DoubleTap fail cleanly in footer
                var noPsk = new MachineEntry { Id = "no-psk", Name = "NoPskBox", Host = "127.0.0.1", Port = 47891 };
                MachineStore.Save([noPsk]);
                window.LoadSavedMachines();
                Dispatcher.UIThread.RunJobs();

                var connectBtn = window.SavedMachinesList
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(Avalonia.Automation.AutomationProperties.GetName(b), "Connect to machine", StringComparison.Ordinal));
                connectBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Pre-shared key", window.StatusFooterText.Text!, StringComparison.OrdinalIgnoreCase);

                // Single filtered match QuickConnect via Enter key
                window.SearchOrQuickConnectBox.Text = "NoPskBox";
                window.SearchOrQuickConnectBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Pre-shared key", window.StatusFooterText.Text!, StringComparison.OrdinalIgnoreCase);

                // Card double-tap triggers connect path cleanly
                var cardBorder = window.SavedMachinesList
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .First(b => b.Tag is MachineEntry);
                var tapLastPointer = new PointerPressedEventArgs(
                    cardBorder,
                    new Pointer(0, PointerType.Mouse, true),
                    cardBorder,
                    new Point(1, 1),
                    0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None);
                cardBorder.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, tapLastPointer));
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("Pre-shared key", window.StatusFooterText.Text!, StringComparison.OrdinalIgnoreCase);

                // Stop host button executes cleanly when no host is running
                window.ApplyHostStatusToUi(new HostServiceStatus(true, false, "Test", null));
                window.StopHostBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 30 && window.HostActionProgress.IsVisible; i++)
                {
                    await Task.Delay(40);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.False(window.HostActionProgress.IsVisible);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, origPsk);
            RestoreConfigDir(tempDir);
        }
    }
}
