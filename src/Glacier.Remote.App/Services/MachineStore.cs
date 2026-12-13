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
            string? overrideDir = Environment.GetEnvironmentVariable("GLACIER_REMOTE_CONFIG_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                return overrideDir;
            }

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
            var parsed = JsonSerializer.Deserialize(json, MachineStoreJsonContext.Default.ListMachineEntry);
            return parsed is null ? [] : Deduplicate(parsed.Where(static m => m is not null));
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

    public static List<MachineEntry> Deduplicate(IEnumerable<MachineEntry> machines)
    {
        ArgumentNullException.ThrowIfNull(machines);

        var result = new List<MachineEntry>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEndpoints = new Dictionary<(string Host, int Port), int>();

        foreach (var entry in machines)
        {
            if (entry is null) continue;

            string normalizedHost = (entry.Host ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(entry.Id) && !seenIds.Add(entry.Id))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(normalizedHost))
            {
                var key = (normalizedHost.ToLowerInvariant(), entry.Port);
                if (seenEndpoints.TryGetValue(key, out int existingIdx))
                {
                    // Prefer the entry that retains an encrypted PSK or richer metadata.
                    if (string.IsNullOrWhiteSpace(result[existingIdx].EncryptedPsk) && !string.IsNullOrWhiteSpace(entry.EncryptedPsk))
                    {
                        result[existingIdx] = entry;
                    }
                    continue;
                }
                seenEndpoints[key] = result.Count;
            }

            result.Add(entry);
        }

        return result;
    }

    public static bool Upsert(List<MachineEntry> machines, MachineEntry entry)
    {
        ArgumentNullException.ThrowIfNull(machines);
        ArgumentNullException.ThrowIfNull(entry);

        int existingIndex = machines.FindIndex(m =>
            (!string.IsNullOrWhiteSpace(entry.Id) && string.Equals(m.Id, entry.Id, StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals((m.Host ?? "").Trim(), (entry.Host ?? "").Trim(), StringComparison.OrdinalIgnoreCase) && m.Port == entry.Port));

        if (existingIndex >= 0)
        {
            var existing = machines[existingIndex];
            existing.Name = entry.Name;
            existing.Host = entry.Host;
            existing.Port = entry.Port;
            existing.Platform = entry.Platform;
            existing.ViewOnly = entry.ViewOnly;
            existing.Notes = entry.Notes;
            if (!string.IsNullOrWhiteSpace(entry.EncryptedPsk))
            {
                existing.EncryptedPsk = entry.EncryptedPsk;
            }
            existing.IsOnline = entry.IsOnline || existing.IsOnline;
            if (!string.IsNullOrWhiteSpace(entry.Resolution)) existing.Resolution = entry.Resolution;
            if (entry.LastSeen is not null) existing.LastSeen = entry.LastSeen;
            return false;
        }

        machines.Add(entry);
        return true;
    }

    public static bool RemoveById(List<MachineEntry> machines, string? id)
    {
        ArgumentNullException.ThrowIfNull(machines);
        if (string.IsNullOrWhiteSpace(id)) return false;

        int removed = machines.RemoveAll(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        return removed > 0;
    }
}
