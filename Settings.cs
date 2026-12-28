using System.Text.Json;

namespace ViudaNegra;

/// <summary>What this person has chosen. Kept in their own user folder, so it survives a new version.</summary>
public class Settings
{
    public string? ModelsFolder { get; set; }
    public string? Token { get; set; }

    private static readonly string File_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ViudaNegra", "settings.json");
    private static readonly object Gate = new();
    private static Settings? current;

    public static Settings Current
    {
        get
        {
            lock (Gate)
            {
                if (current is not null) return current;
                try { current = JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)); }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
                return current ??= new Settings();
            }
        }
    }

    public static void Change(Action<Settings> change)
    {
        var s = Current;
        lock (Gate)
        {
            change(s);
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllText(File_, JsonSerializer.Serialize(s));
        }
    }
}
