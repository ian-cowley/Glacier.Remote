using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.App.Models;

public sealed class MachineEntry : INotifyPropertyChanged
{
    private string _name = "New Machine";
    private string _host = "192.168.1.100";
    private int _port = ProtocolConstants.DefaultControlPort;
    private string _platform = "Linux";
    private bool _viewOnly;
    private string _notes = "";
    private bool _isOnline;
    private double? _latencyMs;
    private bool _isConnecting;
    private string _resolution = "";
    private DateTimeOffset? _lastSeen;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set { string v = value ?? ""; if (_name != v) { _name = v; OnPropertyChanged(); } }
    }

    public string Host
    {
        get => _host;
        set { string v = value ?? ""; if (_host != v) { _host = v; OnPropertyChanged(); OnPropertyChanged(nameof(EndpointText)); OnPropertyChanged(nameof(SubtitleText)); } }
    }

    public int Port
    {
        get => _port;
        set { if (_port != value) { _port = value; OnPropertyChanged(); OnPropertyChanged(nameof(EndpointText)); OnPropertyChanged(nameof(SubtitleText)); } }
    }

    public string Platform
    {
        get => _platform;
        set { string v = value ?? ""; if (_platform != v) { _platform = v; OnPropertyChanged(); OnPropertyChanged(nameof(SubtitleText)); } }
    }

    public bool ViewOnly
    {
        get => _viewOnly;
        set { if (_viewOnly != value) { _viewOnly = value; OnPropertyChanged(); OnPropertyChanged(nameof(ModeBadge)); OnPropertyChanged(nameof(SubtitleText)); } }
    }

    public string Notes
    {
        get => _notes;
        set { string v = value ?? ""; if (_notes != v) { _notes = v; OnPropertyChanged(); } }
    }

    public string EncryptedPsk { get; set; } = "";

    [JsonIgnore]
    public string Psk
    {
        get
        {
            if (string.IsNullOrWhiteSpace(EncryptedPsk)) return "";
            try
            {
                return RemoteSecretStore.Decrypt(EncryptedPsk);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                Trace.WriteLine($"[MachineEntry] Unable to decrypt PSK for '{Name}': {ex.Message}");
                return "";
            }
        }
        set
        {
            string encrypted = string.IsNullOrWhiteSpace(value)
                ? ""
                : RemoteSecretStore.Encrypt(value.Trim());
            if (!string.Equals(EncryptedPsk, encrypted, StringComparison.Ordinal))
            {
                EncryptedPsk = encrypted;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (_isOnline != value)
            {
                _isOnline = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusColor));
            }
        }
    }

    [JsonIgnore]
    public string Resolution
    {
        get => _resolution;
        set { if (_resolution != value) { _resolution = value; OnPropertyChanged(); OnPropertyChanged(nameof(SubtitleText)); } }
    }

    [JsonIgnore]
    public DateTimeOffset? LastSeen
    {
        get => _lastSeen;
        set { _lastSeen = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public double? LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (_latencyMs != value)
            {
                _latencyMs = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    [JsonIgnore]
    public bool IsConnecting
    {
        get => _isConnecting;
        set
        {
            if (_isConnecting != value)
            {
                _isConnecting = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ConnectButtonText));
                OnPropertyChanged(nameof(CanConnect));
            }
        }
    }

    [JsonIgnore]
    public string ConnectButtonText => IsConnecting ? "Connecting..." : "Connect";

    [JsonIgnore]
    public bool CanConnect => !IsConnecting;

    [JsonIgnore]
    public string EndpointText => $"{Host}:{Port}";

    [JsonIgnore]
    public string ModeBadge => ViewOnly ? "View-Only" : "Interactive";

    [JsonIgnore]
    public string StatusText => IsOnline
        ? (LatencyMs is { } ms ? $"Online • {ms:F1} ms" : "Online")
        : "Offline";

    [JsonIgnore]
    public string StatusColor => IsOnline ? "#22C55E" : "#64748B";

    [JsonIgnore]
    public string SubtitleText => string.IsNullOrWhiteSpace(Resolution)
        ? $"{EndpointText}  •  {Platform}  •  {ModeBadge}"
        : $"{EndpointText}  •  {Platform}  •  {Resolution}  •  {ModeBadge}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
