using System.Diagnostics;
using Glacier.Remote.App.Models;
using Glacier.Remote.Protocol.Security;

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
        ArgumentNullException.ThrowIfNull(machine);

        if (string.IsNullOrWhiteSpace(machine.Host))
        {
            return (false, $"Host address is required for '{machine.Name}'.");
        }

        if (machine.Port < 1 || machine.Port > 65535)
        {
            return (false, $"Invalid TCP port {machine.Port} for '{machine.Name}'.");
        }

        string? psk = !string.IsNullOrWhiteSpace(machine.Psk)
            ? machine.Psk.Trim()
            : Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);

        if (string.IsNullOrWhiteSpace(psk))
        {
            return (false, $"Pre-shared key (PSK) is required for '{machine.Name}'. Edit machine settings to set its PSK.");
        }

        if (OperatingSystem.IsWindows())
        {
            string? clientExe = FindWindowsClientBinary();
            if (clientExe is null)
            {
                return (false, "Glacier.Remote.Client.exe not found next to the app.");
            }

            var psi = new ProcessStartInfo(clientExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(clientExe) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add(machine.Host);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(machine.Port.ToString());
            if (machine.ViewOnly)
            {
                psi.ArgumentList.Add("--view-only");
            }
            // Pass PSK via process environment rather than CLI arguments so it is not exposed in process listings.
            psi.Environment[RemoteAuthCrypto.PskEnvironmentVariable] = psk;

            return await Task.Run(async () =>
            {
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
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
                        // Process is still running — viewer window opened cleanly.
                    }
                }

                return (true, $"Connected to '{machine.Name}' ({machine.EndpointText}) via D3D11-Tearing H.264.");
            });
        }

        // On Linux, open our built-in Avalonia cross-platform viewer window on the UI thread (SimdXorLz4)
        var viewer = new Views.CrossPlatformViewerWindow(machine);
        viewer.Show();
        return (true, $"Opened Linux viewer for '{machine.Name}' ({machine.EndpointText}).");
    }
}
