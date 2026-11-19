using System.Text.Json;
using Glacier.Remote.App.Models;

namespace Glacier.Remote.App.Services;

public static class MachineStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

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

    public static List<MachineEntry> Load()
    {
        try
        {
            if (!File.Exists(MachinesFilePath))
            {
                return [];
            }

            string json = File.ReadAllText(MachinesFilePath);
            return JsonSerializer.Deserialize<List<MachineEntry>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void Save(IEnumerable<MachineEntry> machines)
    {
        Directory.CreateDirectory(ConfigDirectory);
        string json = JsonSerializer.Serialize(machines.ToList(), JsonOptions);
        File.WriteAllText(MachinesFilePath, json);
    }
}
