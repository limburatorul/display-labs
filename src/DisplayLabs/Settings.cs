using System.IO;
using System.Text.Json;

namespace DisplayLabs;

/// <summary>What Display Labs remembers between runs, next to the other Protagonist Labs apps.</summary>
public sealed class Settings
{
    /// <summary>Off: nothing contacts GitHub (the only thing Display Labs itself ever sends over the network).</summary>
    public bool CheckForUpdates { get; set; } = true;

    static readonly string File_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProtagonistLabs", "Display Labs", "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }   // first run, or a damaged file: start clean
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
