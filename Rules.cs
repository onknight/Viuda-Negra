using System.Text.Json;
using System.Text.RegularExpressions;

namespace ViudaNegra;

public record ModelType(string Key, string Label, string[] Tasks, string[] Tags, string[] Pins, double HeadroomGb);
public record FormatCheck(string? Maker, string? Family, string Level, string? Note);
public record FormatRule(string Format, string Pattern, FormatCheck[] Checks);

/// <summary>Reads the editable files in the rules folder. They are read fresh each time, so edits show at once.</summary>
public static class Rules
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static List<T> Load<T>(string file) =>
        JsonSerializer.Deserialize<List<T>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rules", file)), Options) ?? [];

    public static List<ModelType> Types() => Load<ModelType>("model-types.json");
    public static List<FolderRule> Folders() => Load<FolderRule>("model-folders.json");
    public static List<BaseRule> Bases() => Load<BaseRule>("base-models.json");
    public static List<KitRule> Kits() => Load<KitRule>("kits.json");
    public static VideoRules Video() =>
        JsonSerializer.Deserialize<VideoRules>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rules", "video-settings.json")), Options)!;
    public static List<FormatRule> Formats() => Load<FormatRule>("format-rules.json");
}

public record Fit(string Level, string Reason, string Format);

/// <summary>Decides the thread: green fits the card, yellow spills into RAM, red won't run.</summary>
public static class FitChecker
{
    private const double GiB = 1073741824.0;
    private const double RamForWindowsGb = 8; // left for Windows and everything else

    public static Fit Check(string fileName, long size, double headroomGb, HardwareScan pc, List<FormatRule> formats)
    {
        var (format, level, note) = Format(fileName, pc.MainCard, formats);
        if (level == "red") return new Fit("red", note, format);

        double vram = pc.MainCard?.VramBytes ?? 0;
        double ram = Math.Max(0, pc.RamBytes - RamForWindowsGb * GiB);
        double need = size + headroomGb * GiB;

        string memory, reason;
        if (need <= vram) (memory, reason) = ("green", "Fits your card.");
        else if (need <= vram + ram)
        {
            memory = "yellow";
            reason = pc.MainCard is null ? "No graphics card found, so this would run from RAM and be very slow."
                : need > (vram + ram) * 0.85 ? "Spills into RAM and only just fits. Very slow."
                : "Spills into RAM. Will run, slower.";
        }
        else return new Fit("red", "Too big for this PC's VRAM and RAM together.", format);

        if (level == "yellow" && memory == "green") return new Fit("yellow", note, format);
        return new Fit(memory, note == "" ? reason : $"{reason} {note}", format);
    }

    private static (string Format, string Level, string Note) Format(string fileName, GraphicsCard? card, List<FormatRule> formats)
    {
        if (fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            var q = Regex.Match(fileName, @"(?<![A-Za-z0-9])(I?Q\d[A-Z0-9_]*|BF16|F16|F32)(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
            return (q.Success ? "GGUF " + q.Value.ToUpperInvariant() : "GGUF", "ok", "");
        }
        foreach (var rule in formats)
        {
            if (!Regex.IsMatch(fileName, rule.Pattern, RegexOptions.IgnoreCase)) continue;
            var hit = rule.Checks.FirstOrDefault(c =>
                (c.Maker is null || c.Maker == card?.Maker) &&
                (c.Family is null || Regex.IsMatch(card?.Family ?? "", c.Family)));
            return (rule.Format, hit?.Level ?? "ok", hit?.Note ?? "");
        }
        return ("", "ok", "");
    }
}
