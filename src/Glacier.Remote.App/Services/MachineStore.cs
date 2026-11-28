using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Glacier.Remote.App.Models;

namespace Glacier.Remote.App.Services;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(List<MachineEntry>))]
internal sealed partial class MachineStoreJsonContext : JsonSerializerContext
{
}

public static class MachineStore
{
    public static string? LastLoadError { get; private set; }

    public static string ConfigDirectory
    {
        get
        {
            string baseDir = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(baseDir, "Glacier.Remote");
        }
    }

    public static string MachinesFilePath => Path.Combine(ConfigDirectory, "machines.json");

    public static List<MachineEntry> Load() => LoadFromPath(MachinesFilePath);

    internal static List<MachineEntry> LoadFromPath(string filePath)
    {
        LastLoadError = null;
        try
        {
            if (!File.Exists(filePath))
            {
                return [];
            }

            string json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize(json, MachineStoreJsonContext.Default.ListMachineEntry) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[MachineStore] Failed to load '{filePath}': {ex.Message}");
            LastLoadError = $"Saved machine config was unreadable ({ex.Message}).";

            try
            {
                if (File.Exists(filePath))
                {
                    string backupPath = $"{filePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                    File.Copy(filePath, backupPath, overwrite: true);
                    LastLoadError += $" Backed up to {Path.GetFileName(backupPath)}.";
                }
            }
            catch (Exception backupEx)
            {
                Trace.WriteLine($"[MachineStore] Failed to back up corrupt config '{filePath}': {backupEx.Message}");
            }

            return [];
        }
    }

    public static void Save(IEnumerable<MachineEntry> machines) => SaveToPath(MachinesFilePath, machines);

    internal static void SaveToPath(string filePath, IEnumerable<MachineEntry> machines)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(machines.ToList(), MachineStoreJsonContext.Default.ListMachineEntry);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(filePath, json);
        }
        else
        {
            using (var fs = File.Open(filePath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(json);
            }

            try
            {
                File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[MachineStore] Failed to set 0600 on '{filePath}': {ex.Message}");
            }
        }
    }
}
