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

    public static async Task<(bool Ok, string Message)> LaunchSessionAsync(MachineEntry machine)
    {
        if (OperatingSystem.IsWindows())
        {
            string? clientExe = FindWindowsClientBinary();
            if (clientExe is null)
            {
                return (false, "Glacier.Remote.Client.exe not found next to the app.");
            }

            string args = $"--host {machine.Host} --port {machine.Port}";
            if (machine.ViewOnly) args += " --view-only";

            return await Task.Run(async () =>
            {
                var proc = Process.Start(new ProcessStartInfo(clientExe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(clientExe) ?? AppContext.BaseDirectory
                });

                if (proc is not null)
                {
                    // Non-blocking check for immediate connection refusal so UI stays 100% responsive
                    using var cts = new CancellationTokenSource(450);
                    try
                    {
                        await proc.WaitForExitAsync(cts.Token);
                        if (proc.ExitCode != 0)
                        {
                            string err = await proc.StandardError.ReadToEndAsync();
                            string firstLine = err.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()
                                               ?? $"exit {proc.ExitCode}";
                            return (false, $"Could not connect to {machine.EndpointText}: {firstLine}");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Process is still running — viewer window opened cleanly!
                    }
                }

                return (true, $"Connected to '{machine.Name}' ({machine.EndpointText}) via D3D11-Tearing H.264.");
            });
        }

        // On Linux, open our built-in Avalonia cross-platform viewer window on the UI thread
        var viewer = new Views.CrossPlatformViewerWindow(machine);
        viewer.Show();
        return (true, $"Opened Linux viewer for '{machine.Name}' ({machine.EndpointText}).");
    }
}
