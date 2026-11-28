using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Glacier.Remote.Protocol.Abstractions;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Linux Wayland (wl-copy / wl-paste) and X11 (xclip) clipboard provider.
/// Auto-populates XDG_RUNTIME_DIR and WAYLAND_DISPLAY so it works cleanly inside systemd --user services.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxClipboard : IClipboardProvider
{
    private readonly string _runtimeDir;
    private readonly string _waylandDisplay;
    private string? _lastSeen;

    public LinuxClipboard()
    {
        uint uid = NativeGStreamer.GetUid();
        _runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{uid}";
        _waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "wayland-0";
    }

    public string? TryReadTextIfChanged()
    {
        string? text = RunReadTool("wl-paste", "--no-newline", "--type", "text/plain")
                       ?? RunReadTool("xclip", "-o", "-selection", "clipboard");

        if (string.IsNullOrEmpty(text)) return null;
        if (string.Equals(text, _lastSeen, StringComparison.Ordinal)) return null;

        _lastSeen = text;
        return text;
    }

    public void WriteText(string text)
    {
        _lastSeen = text;

        if (!RunWriteTool("wl-copy", text, "--type", "text/plain"))
        {
            RunWriteTool("xclip", text, "-i", "-selection", "clipboard");
        }
    }

    private string? RunReadTool(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);
            psi.Environment["XDG_RUNTIME_DIR"] = _runtimeDir;
            psi.Environment["WAYLAND_DISPLAY"] = _waylandDisplay;

            using var p = Process.Start(psi);
            if (p is null) return null;

            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1000) || p.ExitCode != 0) return null;
            return output;
        }
        catch (Win32Exception ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard helper '{exe}' unavailable: {ex.Message}");
            return null;
        }
        catch (IOException ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard read I/O error ({exe}): {ex.Message}");
            return null;
        }
        catch (InvalidOperationException ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard read error ({exe}): {ex.Message}");
            return null;
        }
    }

    private bool RunWriteTool(string exe, string text, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string arg in args) psi.ArgumentList.Add(arg);
            psi.Environment["XDG_RUNTIME_DIR"] = _runtimeDir;
            psi.Environment["WAYLAND_DISPLAY"] = _waylandDisplay;

            // Note: wl-copy forks a background clipboard owner; do NOT wait indefinitely on stdout/stderr.
            using var p = Process.Start(psi);
            if (p is null) return false;

            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            p.StandardInput.BaseStream.Write(utf8, 0, utf8.Length);
            p.StandardInput.Close();
            p.WaitForExit(500);
            return true;
        }
        catch (Win32Exception ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard helper '{exe}' unavailable: {ex.Message}");
            return false;
        }
        catch (IOException ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard write I/O error ({exe}): {ex.Message}");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            Trace.WriteLine($"[LinuxClipboard] Clipboard write error ({exe}): {ex.Message}");
            return false;
        }
    }
}
