using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Glacier.Remote.App.Services;

public readonly record struct HostServiceStatus(
    bool IsRunning,
    bool IsAutoStartEnabled,
    string BackendLabel,
    string? HostBinaryPath);

/// <summary>
/// Cross-platform, non-blocking local Glacier.Remote.Host service controller.
/// Uses <see cref="ProcessStartInfo.ArgumentList"/> exclusively (never shell-interpolated strings)
/// and manages a 0600 local host PSK file (<c>host.psk</c>) so secrets never appear on CLI arguments.
/// </summary>
public static class HostServiceManager
{
    private const string LinuxServiceName = "glacier-remote-host.service";
    private const string WindowsTaskName = "GlacierRemoteHost";

    private static bool? s_cachedAutoStart;

    public static string LocalHostPskFilePath => Path.Combine(MachineStore.ConfigDirectory, "host.psk");

    public static string EnsureLocalHostPskFile() => EnsureLocalHostPskFileAt(LocalHostPskFilePath);

    internal static string EnsureLocalHostPskFileAt(string pskFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pskFilePath);
        if (File.Exists(pskFilePath))
        {
            string existing = File.ReadAllText(pskFilePath).Trim();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return pskFilePath;
            }
        }

        string? dir = Path.GetDirectoryName(pskFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] entropy = RandomNumberGenerator.GetBytes(32);
        string psk = Convert.ToBase64String(entropy).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        CryptographicOperations.ZeroMemory(entropy);

        string tempPath = $"{pskFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(tempPath, psk);
            }
            else
            {
                using (var fs = File.Open(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                using (var writer = new StreamWriter(fs))
                {
                    writer.Write(psk);
                }
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(tempPath, pskFilePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { Trace.WriteLine($"[HostServiceManager] Cleanup temp PSK failed: {ex.Message}"); }
            }
            throw;
        }

        return pskFilePath;
    }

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
        catch (Exception ex) when (ex is NetworkInformationException or SocketException)
        {
            Trace.WriteLine($"[HostServiceManager] Network interface enumeration failed: {ex.Message}");
        }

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

    public static Task<HostServiceStatus> GetStatusAsync(bool refreshAutoStart = false) =>
        Task.Run(() => GetStatusCore(refreshAutoStart));

    private static HostServiceStatus GetStatusCore(bool refreshAutoStart)
    {
        string? binary = FindHostBinary();

        if (OperatingSystem.IsLinux())
        {
            bool active = IsHostProcessRunning()
                          || RunCommandExitCode("systemctl", "--user", "is-active", "--quiet", LinuxServiceName) == 0;
            if (refreshAutoStart || s_cachedAutoStart is null)
            {
                s_cachedAutoStart = RunCommandExitCode("systemctl", "--user", "is-enabled", "--quiet", LinuxServiceName) == 0;
            }
            return new HostServiceStatus(active, s_cachedAutoStart.Value, "systemd --user", binary);
        }

        if (OperatingSystem.IsWindows())
        {
            bool running = IsHostProcessRunning();
            if (refreshAutoStart || s_cachedAutoStart is null)
            {
                s_cachedAutoStart = RunCommandExitCode("schtasks", "/Query", "/TN", WindowsTaskName) == 0;
            }
            return new HostServiceStatus(running, s_cachedAutoStart.Value, "Windows User Service", binary);
        }

        return new HostServiceStatus(IsHostProcessRunning(), false, "Local Process", binary);
    }

    public static async Task<(bool Ok, string Message)> StartAsync(int fps = 60, int bitrateMbps = 16)
    {
        fps = Math.Clamp(fps, 1, 240);
        bitrateMbps = Math.Clamp(bitrateMbps, 2, 100);
        string? binary = FindHostBinary();
        if (binary is null)
        {
            return (false, "Glacier.Remote.Host binary not found next to the app.");
        }

        string pskFile = EnsureLocalHostPskFile();

        if (OperatingSystem.IsLinux())
        {
            EnsureLinuxSystemdUnit(binary, fps, Math.Min(bitrateMbps, 8), pskFile);
            int code = await RunCommandAsync("systemctl", "--user", "start", LinuxServiceName);
            return code == 0
                ? (true, $"Started systemd user service (PSK file: {pskFile}).")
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
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(binary) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("--fps");
            psi.ArgumentList.Add(fps.ToString());
            psi.ArgumentList.Add("--bitrate");
            psi.ArgumentList.Add(bitrateMbps.ToString());
            psi.ArgumentList.Add("--psk-file");
            psi.ArgumentList.Add(pskFile);

            using var proc = Process.Start(psi);
            await Task.Delay(350);
            return IsHostProcessRunning()
                ? (true, $"Started Glacier.Remote.Host ({fps} FPS, {bitrateMbps} Mbps, PSK file: {pskFile}).")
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
            await RunCommandAsync("systemctl", "--user", "stop", LinuxServiceName);
        }

        int killed = 0;
        foreach (var proc in Process.GetProcessesByName("Glacier.Remote.Host"))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
                killed++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                Trace.WriteLine($"[HostServiceManager] Process kill skipped: {ex.Message}");
            }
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
                string pskFile = EnsureLocalHostPskFile();
                EnsureLinuxSystemdUnit(binary!, fps, Math.Min(bitrateMbps, 8), pskFile);
                int code = await RunCommandAsync("systemctl", "--user", "enable", LinuxServiceName);
                if (code == 0) s_cachedAutoStart = true;
                return code == 0
                    ? (true, "Enabled auto-start on login (systemd --user).")
                    : (false, $"systemctl --user enable failed (exit {code}).");
            }
            else
            {
                await RunCommandAsync("systemctl", "--user", "disable", LinuxServiceName);
                s_cachedAutoStart = false;
                return (true, "Disabled auto-start on login (systemd --user).");
            }
        }

        if (OperatingSystem.IsWindows())
        {
            if (enable)
            {
                string pskFile = EnsureLocalHostPskFile();
                IReadOnlyList<string> args = BuildWindowsSchtasksCreateArgs(
                    WindowsTaskName,
                    binary!,
                    fps,
                    bitrateMbps,
                    pskFile);
                int code = await RunCommandAsync("schtasks", args);
                if (code == 0) s_cachedAutoStart = true;
                return code == 0
                    ? (true, "Enabled Windows On-Logon Host Service (Task Scheduler).")
                    : (false, $"schtasks /Create failed (exit {code}).");
            }
            else
            {
                await RunCommandAsync("schtasks", "/Delete", "/F", "/TN", WindowsTaskName);
                s_cachedAutoStart = false;
                return (true, "Disabled Windows On-Logon Host Service.");
            }
        }

        return (false, "Auto-start is only supported on Windows and Linux.");
    }

    internal static IReadOnlyList<string> BuildWindowsSchtasksCreateArgs(
        string taskName,
        string hostBinaryPath,
        int fps,
        int bitrateMbps,
        string pskFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostBinaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pskFilePath);
        fps = Math.Clamp(fps, 1, 240);
        bitrateMbps = Math.Clamp(bitrateMbps, 2, 100);

        string taskCommand = $"\"{hostBinaryPath}\" --fps {fps} --bitrate {bitrateMbps} --psk-file \"{pskFilePath}\"";
        return
        [
            "/Create",
            "/F",
            "/SC",
            "ONLOGON",
            "/TN",
            taskName,
            "/TR",
            taskCommand
        ];
    }

    internal static string BuildLinuxSystemdUnitContent(
        string hostBinaryPath,
        int fps,
        int bitrateMbps,
        string pskFilePath)
    {
        string escapedBinary = EscapeSystemdArg(hostBinaryPath);
        string escapedPskFile = EscapeSystemdArg(pskFilePath);

        return $"""
            [Unit]
            Description=Glacier.Remote Low-Latency LAN Remote Desktop Host
            After=graphical-session.target pipewire.service

            [Service]
            Type=simple
            ExecStart="{escapedBinary}" --fps {fps} --bitrate {bitrateMbps} --psk-file "{escapedPskFile}"
            Restart=always
            RestartSec=3
            Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1

            [Install]
            WantedBy=default.target
            """;
    }

    internal static string EscapeSystemdArg(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new ArgumentException("Systemd argument must not contain CR, LF, or NUL characters.", nameof(value));
        }

        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal)
            .Replace("$", "$$", StringComparison.Ordinal);
    }

    public static void EnsureLinuxSystemdUnit(string hostBinaryPath, int fps = 60, int bitrateMbps = 6, string? pskFilePath = null)
    {
        string resolvedPskFile = pskFilePath ?? EnsureLocalHostPskFile();
        string systemdDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "systemd", "user");
        EnsureLinuxSystemdUnitAt(systemdDir, hostBinaryPath, fps, bitrateMbps, resolvedPskFile, runDaemonReload: true);
    }

    internal static string EnsureLinuxSystemdUnitAt(
        string systemdDir,
        string hostBinaryPath,
        int fps = 60,
        int bitrateMbps = 6,
        string? pskFilePath = null,
        bool runDaemonReload = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemdDir);
        string resolvedPskFile = pskFilePath ?? EnsureLocalHostPskFile();
        Directory.CreateDirectory(systemdDir);

        string unitPath = Path.Combine(systemdDir, LinuxServiceName);
        string unitContent = BuildLinuxSystemdUnitContent(hostBinaryPath, Math.Clamp(fps, 1, 240), Math.Clamp(bitrateMbps, 2, 100), resolvedPskFile);

        File.WriteAllText(unitPath, unitContent);
        if (runDaemonReload)
        {
            RunCommandExitCode("systemctl", "--user", "daemon-reload");
        }
        return unitPath;
    }

    private static bool IsHostProcessRunning()
    {
        var procs = Process.GetProcessesByName("Glacier.Remote.Host");
        bool any = procs.Length > 0;
        foreach (var p in procs) p.Dispose();
        return any;
    }

    private static int RunCommandExitCode(string fileName, params string[] args) =>
        RunCommandExitCode(fileName, (IReadOnlyList<string>)args);

    private static int RunCommandExitCode(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);

            using var p = Process.Start(psi);
            if (p is null) return -1;
            p.WaitForExit(3000);
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Trace.WriteLine($"[HostServiceManager] Command '{fileName}' failed: {ex.Message}");
            return -1;
        }
    }

    private static Task<int> RunCommandAsync(string fileName, params string[] args) =>
        RunCommandAsync(fileName, (IReadOnlyList<string>)args);

    private static async Task<int> RunCommandAsync(string fileName, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);

            using var p = Process.Start(psi);
            if (p is null) return -1;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Trace.WriteLine($"[HostServiceManager] Async command '{fileName}' failed: {ex.Message}");
            return -1;
        }
    }
}
