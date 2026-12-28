using System.Text.RegularExpressions;

namespace ViudaNegra;

public record VideoTier(double MinVramGb, int Width, int Height, int Frames, int Next);
public record VideoModel(string Match, int Fps, int TestSteps = 0, int Steps = 0, string? Note = null);
public record VideoRules(VideoTier[] Tiers, double TiledBelowGb, VideoModel[] Models, string FastVersions);

/// <summary>One setting to type into the video program, and why.</summary>
public record Tip(string Name, string Value, string Why);

/// <summary>
/// Suggests settings for a first video on this card. The last step, turning the result into pictures, can need far more
/// memory than the model itself, so these start small on purpose.
/// </summary>
public static class VideoTips
{
    public static List<Tip> For(string about, string level, long vramBytes)
    {
        var rules = Rules.Video();
        if (vramBytes <= 0 || rules.Tiers.Length == 0) return [];
        double vram = vramBytes / 1073741824.0;
        var tiers = rules.Tiers.OrderBy(t => t.MinVramGb).ToList();
        int at = Math.Max(0, tiers.FindLastIndex(t => t.MinVramGb <= vram));
        if (level != "green") at = Math.Max(0, at - 1); // already spilling, so go a size down
        var tier = tiers[at];
        var model = rules.Models.FirstOrDefault(m => Regex.IsMatch(about, m.Match, RegexOptions.IgnoreCase));

        string Seconds(int frames) => model is null ? "" : $"about {(double)frames / model.Fps:0.0} seconds";
        var tips = new List<Tip>
        {
            new("Size", $"{tier.Width} x {tier.Height}", $"For a tall video, swap them round. If you start from a picture in Mantis or SwarmUI, also set Video Resolution to Image, or it ignores this size.{(model?.Note is { } note && tier.Height < 704 ? " " + note : "")}"),
            new("Frames", $"{tier.Frames}", $"{(model is null ? "" : $"That's {Seconds(tier.Frames)}. ")}If it goes well, try {tier.Next} next. If your program won't take that exact number, the nearest is fine."),
        };
        if (model is { Steps: > 0 } && !Regex.IsMatch(about, rules.FastVersions, RegexOptions.IgnoreCase))
            tips.Add(new("Steps", $"{model.TestSteps}", $"Go up to {model.Steps} for one you want to keep."));
        if (vram < rules.TiledBelowGb)
            tips.Add(new("Tiled decoding", "On", "The last step can use far more memory than the model, and freeze the PC. This does it in small pieces. In Mantis and SwarmUI it's VAE Tile Size, at 256. In ComfyUI, use the VAE Decode (Tiled) node."));
        return tips;
    }
}
