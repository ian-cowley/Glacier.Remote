using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Glacier.Remote.App.Services;

public readonly record struct HostServiceStatus(
    bool IsRunning,
    bool IsAutoStartEnabled,
    string BackendLabel,
    string? HostBinaryPath);

/// <summary>
/// Cross-platform, non-blocking local Glacier.Remote.Host service controller.
/// - Linux: manages ~/.config/systemd/user/glacier-remote-host.service via systemctl --user.
/// - Windows: manages interactive user-session host process + OnLogon Task Scheduler entry
///   (required so DXGI Desktop Duplication &amp; SendInput run in Session 1, avoiding Session 0 isolation).
/// </summary>
public static class HostServiceManager
{
    private const string LinuxServiceName = "glacier-remote-host.service";
    private const string WindowsTaskName = "GlacierRemoteHost";

    private static bool? s_cachedAutoStart;

    public static string GetLocalLanIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        string ip = ua.Address.ToString();
                        if (!ip.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            return ip;
                        }
                    }
                }
            }
        }
        catch { }

        return "127.0.0.1";
    }

    public static string? FindHostBinary()
    {
        string exeName = OperatingSystem.IsWindows() ? "Glacier.Remote.Host.exe" : "Glacier.Remote.Host";
        string baseDir = AppContext.BaseDirectory;

        string[] candidates =
        [
            Path.Combine(baseDir, exeName),
            Path.GetFullPath(Path.Combine(baseDir, "..", exeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Glacier.Remote.Host", "bin", "Release", "net10.0", exeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Glacier.Remote.Host", "bin", "Debug", "net10.0", exeName)),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "glacier_remote", exeName)
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        return null;
    }

    /// <summary>
    /// Non-blocking async status query. Caches auto-start state unless <paramref name="refreshAutoStart"/> is true
    /// so periodic UI polling never spawns schtasks.exe / systemctl on the UI thread.
    /// </summary>
    public static Task<HostServiceStatus> GetStatusAsync(bool refreshAutoStart = false) =>
        Task.Run(() => GetStatusCore(refreshAutoStart));

    private static HostServiceStatus GetStatusCore(bool refreshAutoStart)
    {
        string? binary = FindHostBinary();

        if (OperatingSystem.IsLinux())
        {
            bool active = IsHostProcessRunning()
                          || RunCommandExitCode("systemctl", $"--user is-active --quiet {LinuxServiceName}") == 0;
            if (refreshAutoStart || s_cachedAutoStart is null)
            {
                s_cachedAutoStart = RunCommandExitCode("systemctl", $"--user is-enabled --quiet {LinuxServiceName}") == 0;
            }
            return new HostServiceStatus(active, s_cachedAutoStart.Value, "systemd --user", binary);
        }

        if (OperatingSystem.IsWindows())
        {
            bool running = IsHostProcessRunning();
            if (refreshAutoStart || s_cachedAutoStart is null)
            {
                s_cachedAutoStart = RunCommandExitCode("schtasks", $"/Query /TN \"{WindowsTaskName}\"") == 0;
            }
            return new HostServiceStatus(running, s_cachedAutoStart.Value, "Windows User Service", binary);
        }

        return new HostServiceStatus(IsHostProcessRunning(), false, "Local Process", binary);
    }

    public static async Task<(bool Ok, string Message)> StartAsync(int fps = 60, int bitrateMbps = 16)
    {
        string? binary = FindHostBinary();
        if (binary is null)
        {
            return (false, "Glacier.Remote.Host binary not found next to the app.");
        }

        if (OperatingSystem.IsLinux())
        {
            EnsureLinuxSystemdUnit(binary, fps, Math.Min(bitrateMbps, 8));
            int code = await RunCommandAsync("systemctl", $"--user start {LinuxServiceName}");
            return code == 0
                ? (true, "Started systemd user service (glacier-remote-host.service).")
                : (false, $"systemctl --user start failed (exit {code}).");
        }

        if (IsHostProcessRunning())
        {
            return (true, "Glacier.Remote.Host is already running.");
        }

        try
        {
            string logDir = MachineStore.ConfigDirectory;
            Directory.CreateDirectory(logDir);

            var psi = new ProcessStartInfo(binary)
            {
                Arguments = $"--fps {fps} --bitrate {bitrateMbps}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(binary) ?? AppContext.BaseDirectory
            };
            Process.Start(psi);
            await Task.Delay(350);
            return IsHostProcessRunning()
                ? (true, $"Started Glacier.Remote.Host ({fps} FPS, {bitrateMbps} Mbps).")
                : (false, "Host process exited immediately after launch.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to start host: {ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> StopAsync()
    {
        if (OperatingSystem.IsLinux())
        {
            await RunCommandAsync("systemctl", $"--user stop {LinuxServiceName}");
        }

        int killed = 0;
        foreach (var proc in Process.GetProcessesByName("Glacier.Remote.Host"))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
                killed++;
            }
            catch { }
            finally { proc.Dispose(); }
        }

        await Task.Delay(250);
        return (true, killed > 0 ? $"Stopped Glacier.Remote.Host ({killed} process)." : "Glacier.Remote.Host stopped.");
    }

    public static async Task<(bool Ok, string Message)> SetAutoStartAsync(bool enable, int fps = 60, int bitrateMbps = 16)
    {
        string? binary = FindHostBinary();
        if (enable && binary is null)
        {
            return (false, "Glacier.Remote.Host binary not found.");
        }

        if (OperatingSystem.IsLinux())
        {
            if (enable)
            {
                EnsureLinuxSystemdUnit(binary!, fps, Math.Min(bitrateMbps, 8));
                int code = await RunCommandAsync("systemctl", $"--user enable {LinuxServiceName}");
                if (code == 0) s_cachedAutoStart = true;
                return code == 0
                    ? (true, "Enabled auto-start on login (systemd --user).")
                    : (false, $"systemctl --user enable failed (exit {code}).");
            }
            else
            {
                await RunCommandAsync("systemctl", $"--user disable {LinuxServiceName}");
                s_cachedAutoStart = false;
                return (true, "Disabled auto-start on login (systemd --user).");
            }
        }

        if (OperatingSystem.IsWindows())
        {
            if (enable)
            {
                string taskCmd = $"\\\"{binary}\\\" --fps {fps} --bitrate {bitrateMbps}";
                int code = await RunCommandAsync(
                    "schtasks",
                    $"/Create /F /SC ONLOGON /TN \"{WindowsTaskName}\" /TR \"{taskCmd}\"");
                if (code == 0) s_cachedAutoStart = true;
                return code == 0
                    ? (true, "Enabled Windows On-Logon Host Service (Task Scheduler).")
                    : (false, $"schtasks /Create failed (exit {code}).");
            }
            else
            {
                await RunCommandAsync("schtasks", $"/Delete /F /TN \"{WindowsTaskName}\"");
                s_cachedAutoStart = false;
                return (true, "Disabled Windows On-Logon Host Service.");
            }
        }

        return (false, "Auto-start is only supported on Windows and Linux.");
    }

    public static void EnsureLinuxSystemdUnit(string hostBinaryPath, int fps = 60, int bitrateMbps = 6)
    {
        string systemdDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "systemd", "user");
        Directory.CreateDirectory(systemdDir);

        string unitPath = Path.Combine(systemdDir, LinuxServiceName);
        string unitContent = $"""
            [Unit]
            Description=Glacier.Remote Low-Latency LAN Remote Desktop Host
            After=graphical-session.target pipewire.service

            [Service]
            Type=simple
            ExecStart={hostBinaryPath} --fps {fps} --bitrate {bitrateMbps}
            Restart=always
            RestartSec=3
            Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1

            [Install]
            WantedBy=default.target
            """;

        File.WriteAllText(unitPath, unitContent);
        RunCommandExitCode("systemctl", "--user daemon-reload");
    }

    private static bool IsHostProcessRunning()
    {
        var procs = Process.GetProcessesByName("Glacier.Remote.Host");
        bool any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    private static int RunCommandExitCode(string fileName, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p is null) return -1;
            p.WaitForExit(3000);
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static async Task<int> RunCommandAsync(string fileName, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p is null) return -1;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
