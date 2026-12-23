using System.ComponentModel;
using System.Net;
using Glacier.Remote.App.Models;
using Glacier.Remote.App.Services;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Wire;
using Xunit;

namespace Glacier.Remote.Tests;

public sealed class AppModelsAndServicesTests
{
    [Fact]
    public void MachineEntry_PropertiesNotifyAndPskRoundTripsSafely()
    {
        var entry = new MachineEntry();
        var changed = new List<string?>();
        entry.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.Equal(ProtocolConstants.DefaultControlPort, entry.Port);
        Assert.Equal("Offline", entry.StatusText);
        Assert.Equal("#64748B", entry.StatusColor);
        Assert.Equal("Interactive", entry.ModeBadge);
        Assert.Equal("Connect", entry.ConnectButtonText);
        Assert.True(entry.CanConnect);

        entry.Name = "Lab Desktop";
        entry.Host = "192.0.2.42";
        entry.Port = 47900;
        entry.Platform = "Windows";
        entry.ViewOnly = true;
        entry.Notes = "Upstairs";
        entry.Psk = "  my-secret-psk  ";
        entry.IsOnline = true;
        entry.LatencyMs = 2.5;
        entry.Resolution = "2560x1440";
        entry.LastSeen = DateTimeOffset.UtcNow;
        entry.IsConnecting = true;

        Assert.Contains(nameof(MachineEntry.EndpointText), changed);
        Assert.Contains(nameof(MachineEntry.SubtitleText), changed);
        Assert.Contains(nameof(MachineEntry.ModeBadge), changed);
        Assert.Contains(nameof(MachineEntry.StatusColor), changed);
        Assert.Contains(nameof(MachineEntry.StatusText), changed);
        Assert.Contains(nameof(MachineEntry.ConnectButtonText), changed);
        Assert.Contains(nameof(MachineEntry.CanConnect), changed);

        Assert.Equal("192.0.2.42:47900", entry.EndpointText);
        Assert.Equal("View-Only", entry.ModeBadge);
        Assert.Equal("#22C55E", entry.StatusColor);
        Assert.Equal("Online \u2022 2.5 ms", entry.StatusText);
        Assert.Equal("192.0.2.42:47900  \u2022  Windows  \u2022  2560x1440  \u2022  View-Only", entry.SubtitleText);
        Assert.Equal("Connecting...", entry.ConnectButtonText);
        Assert.False(entry.CanConnect);
        Assert.Equal("my-secret-psk", entry.Psk);

        // Online without latency omits ms suffix; clearing resolution omits resolution segment
        entry.LatencyMs = null;
        entry.Resolution = "";
        Assert.Equal("Online", entry.StatusText);
        Assert.Equal("192.0.2.42:47900  \u2022  Windows  \u2022  View-Only", entry.SubtitleText);

        // Corrupt EncryptedPsk returns empty string without throwing
        entry.EncryptedPsk = "GCM3:not-valid-base64!!!";
        Assert.Equal("", entry.Psk);

        // Setting empty PSK clears EncryptedPsk
        entry.Psk = "   ";
        Assert.Equal("", entry.EncryptedPsk);

        // Null coercion guards
        entry.Name = null!;
        entry.Host = null!;
        entry.Platform = null!;
        entry.Notes = null!;
        Assert.Equal("", entry.Name);
        Assert.Equal("", entry.Host);
        Assert.Equal("", entry.Platform);
        Assert.Equal("", entry.Notes);
    }

    [Fact]
    public void MachineStore_CrudDedupMissingAndCorruptJson_IsolatedTempDir()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_store_crud_{Guid.NewGuid():N}");
        string? origDir = Environment.GetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", tempDir);
            Assert.Equal(tempDir, MachineStore.ConfigDirectory);
            Assert.Equal(Path.Combine(tempDir, "machines.json"), MachineStore.MachinesFilePath);
            Assert.Equal(Path.Combine(tempDir, "host.psk"), HostServiceManager.LocalHostPskFilePath);
            Assert.True(File.Exists(HostServiceManager.EnsureLocalHostPskFile()));

            // BuildAvaloniaApp creates an AppBuilder without launching desktop lifetime
            Assert.NotNull(Glacier.Remote.App.Program.BuildAvaloniaApp());

            // Missing file loads empty without error
            Assert.Empty(MachineStore.Load());
            Assert.Null(MachineStore.LastLoadError);

            var list = new List<MachineEntry>();
            var m1 = new MachineEntry { Id = "id-1", Name = "Alpha", Host = "198.51.100.1", Port = 47891, Psk = "psk-1" };
            var m2 = new MachineEntry { Id = "id-2", Name = "Beta", Host = "198.51.100.2", Port = 47891, Platform = "Windows" };
            Assert.True(MachineStore.Upsert(list, m1));
            Assert.True(MachineStore.Upsert(list, m2));

            // Upsert by matching endpoint updates instead of duplicating, preserving EncryptedPsk if blank
            var m1Updated = new MachineEntry { Id = "id-new", Name = "Alpha Renamed", Host = " 198.51.100.1 ", Port = 47891, Notes = "Updated" };
            Assert.False(MachineStore.Upsert(list, m1Updated));
            Assert.Equal(2, list.Count);
            Assert.Equal("Alpha Renamed", list[0].Name);
            Assert.Equal("psk-1", list[0].Psk);

            // Save & Load via ConfigDirectory override
            MachineStore.Save(list);
            Assert.True(File.Exists(MachineStore.MachinesFilePath));
            var reloaded = MachineStore.Load();
            Assert.Equal(2, reloaded.Count);
            Assert.Equal("Alpha Renamed", reloaded[0].Name);
            Assert.Equal("psk-1", reloaded[0].Psk);

            // Deduplicate handles duplicate IDs, duplicate endpoints, and null entries
            var dupes = new MachineEntry[]
            {
                null!,
                new MachineEntry { Id = "dup-1", Name = "First", Host = "198.51.100.5", Port = 47891 },
                new MachineEntry { Id = "dup-1", Name = "DupId", Host = "198.51.100.6", Port = 47891 },
                new MachineEntry { Id = "dup-2", Name = "WithPsk", Host = "198.51.100.5", Port = 47891, Psk = "secret-5" }
            };
            var deduped = MachineStore.Deduplicate(dupes);
            Assert.Single(deduped);
            Assert.Equal("WithPsk", deduped[0].Name);
            Assert.Equal("secret-5", deduped[0].Psk);

            // RemoveById
            Assert.False(MachineStore.RemoveById(list, ""));
            Assert.False(MachineStore.RemoveById(list, "non-existent"));
            Assert.True(MachineStore.RemoveById(list, "id-1"));
            Assert.Single(list);

            // Corrupt JSON creates backup and reports LastLoadError
            File.WriteAllText(MachineStore.MachinesFilePath, "[{\"Name\": broken");
            var afterCorrupt = MachineStore.Load();
            Assert.Empty(afterCorrupt);
            Assert.NotNull(MachineStore.LastLoadError);
            Assert.NotEmpty(Directory.GetFiles(tempDir, "machines.json.corrupt.*"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR", origDir);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ClientLauncher_GuardsInvalidInputs_AndHandlesMissingOrFailingClient()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => ClientLauncher.LaunchSessionAsync(null!));

        var noHost = new MachineEntry { Name = "NoHost", Host = "  ", Port = 47891, Psk = "secret" };
        var resNoHost = await ClientLauncher.LaunchSessionAsync(noHost);
        Assert.False(resNoHost.Ok);
        Assert.Contains("Host address", resNoHost.Message, StringComparison.OrdinalIgnoreCase);

        var badPort = new MachineEntry { Name = "BadPort", Host = "127.0.0.1", Port = 70000, Psk = "secret" };
        var resBadPort = await ClientLauncher.LaunchSessionAsync(badPort);
        Assert.False(resBadPort.Ok);
        Assert.Contains("Invalid TCP port", resBadPort.Message, StringComparison.OrdinalIgnoreCase);

        string? origPsk = Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, "");
            var noPsk = new MachineEntry { Name = "NoPsk", Host = "127.0.0.1", Port = 47891 };
            var resNoPsk = await ClientLauncher.LaunchSessionAsync(noPsk);
            Assert.False(resNoPsk.Ok);
            Assert.Contains("Pre-shared key", resNoPsk.Message, StringComparison.OrdinalIgnoreCase);

            // Test binary lookup + launch attempt against closed loopback port when binary is present on Windows
            string? bin = ClientLauncher.FindWindowsClientBinary();
            if (OperatingSystem.IsWindows() && bin is not null)
            {
                Assert.True(File.Exists(bin));
                var unreachable = new MachineEntry
                {
                    Name = "DeadLoopback",
                    Host = "127.0.0.1",
                    Port = 47999,
                    ViewOnly = true,
                    Psk = "test-psk"
                };
                var launchRes = await ClientLauncher.LaunchSessionAsync(unreachable);
                // Client either exits immediately with connection refused (Ok=false) or starts cleanly
                Assert.False(string.IsNullOrWhiteSpace(launchRes.Message));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, origPsk);
        }
    }

    [Fact]
    public async Task HostServiceManager_PskFileStatusLanIpAndSystemdUnit_WorkSafely()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_hostmgr_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.Throws<ArgumentException>(() => HostServiceManager.EnsureLocalHostPskFileAt(" "));

            // Creates new PSK file
            string pskPath = Path.Combine(tempDir, "sub", "host.psk");
            string created = HostServiceManager.EnsureLocalHostPskFileAt(pskPath);
            Assert.Equal(pskPath, created);
            string firstKey = File.ReadAllText(pskPath).Trim();
            Assert.True(firstKey.Length >= 32);

            // Reuses existing non-empty PSK file
            string reused = HostServiceManager.EnsureLocalHostPskFileAt(pskPath);
            Assert.Equal(firstKey, File.ReadAllText(reused).Trim());

            // Regenerates whitespace-only PSK file
            File.WriteAllText(pskPath, "   \n");
            HostServiceManager.EnsureLocalHostPskFileAt(pskPath);
            string regenKey = File.ReadAllText(pskPath).Trim();
            Assert.NotEqual("", regenKey);

            // LAN IP is valid IPv4
            string lanIp = HostServiceManager.GetLocalLanIp();
            Assert.True(IPAddress.TryParse(lanIp, out _));

            // FindHostBinary & GetStatusAsync return non-empty status
            string? hostBin = HostServiceManager.FindHostBinary();
            var status = await HostServiceManager.GetStatusAsync(refreshAutoStart: true);
            Assert.False(string.IsNullOrWhiteSpace(status.BackendLabel));
            if (hostBin is not null)
            {
                Assert.True(File.Exists(hostBin));
            }

            // Arg clamping & systemd unit file generation in isolated temp directory
            var schtasksArgs = HostServiceManager.BuildWindowsSchtasksCreateArgs(
                "GlacierRemoteHost",
                @"C:\Glacier\Glacier.Remote.Host.exe",
                fps: 999,
                bitrateMbps: 1,
                pskPath);
            Assert.Contains("--fps 240 --bitrate 2", schtasksArgs[7], StringComparison.Ordinal);

            Assert.Throws<ArgumentException>(() =>
                HostServiceManager.BuildWindowsSchtasksCreateArgs("", "a.exe", 60, 10, pskPath));

            string systemdDir = Path.Combine(tempDir, "systemd", "user");
            string unitPath = HostServiceManager.EnsureLinuxSystemdUnitAt(
                systemdDir,
                "/opt/glacier/Glacier.Remote.Host",
                fps: 0,
                bitrateMbps: 500,
                pskFilePath: pskPath,
                runDaemonReload: false);
            Assert.True(File.Exists(unitPath));
            string unitText = File.ReadAllText(unitPath);
            Assert.Contains("--fps 1 --bitrate 100", unitText, StringComparison.Ordinal);
            Assert.Contains(HostServiceManager.EscapeSystemdArg(pskPath), unitText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
