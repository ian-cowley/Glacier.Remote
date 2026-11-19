using System.Diagnostics;
using Glacier.Remote.App.Models;

namespace Glacier.Remote.App.Services;

public static class ClientLauncher
{
    public static string? FindWindowsClientBinary()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Glacier.Remote.Client.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Glacier.Remote.Client.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Glacier.Remote.Client", "bin", "Release", "net10.0", "Glacier.Remote.Client.exe")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Glacier.Remote.Client", "bin", "Debug", "net10.0", "Glacier.Remote.Client.exe"))
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        return null;
    }

    public static (bool Ok, string Message) LaunchSession(MachineEntry machine)
    {
        if (OperatingSystem.IsWindows())
        {
            string? clientExe = FindWindowsClientBinary();
            if (clientExe is null)
            {
                return (false, "Glacier.Remote.Client.exe not found. Build Glacier.Remote.slnx first.");
            }

            string args = $"--host {machine.Host} --port {machine.Port}";
            if (machine.ViewOnly) args += " --view-only";

            var proc = Process.Start(new ProcessStartInfo(clientExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(clientExe) ?? AppContext.BaseDirectory
            });

            if (proc is not null)
            {
                // Brief check for immediate connection failure so the user sees why it didn't open
                if (proc.WaitForExit(400) && proc.ExitCode != 0)
                {
                    string err = proc.StandardError.ReadToEnd().Trim();
                    string firstLine = err.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? $"exit {proc.ExitCode}";
                    return (false, $"Could not connect to {machine.EndpointText}: {firstLine}");
                }
            }

            return (true, $"Launched D3D11-Tearing H.264 viewer for '{machine.Name}' ({machine.EndpointText}).");
        }

        // On Linux, open our built-in Avalonia cross-platform viewer window
        var viewer = new Views.CrossPlatformViewerWindow(machine);
        viewer.Show();
        return (true, $"Opened Linux viewer for '{machine.Name}' ({machine.EndpointText}).");
    }
}
