using System.Text.Json;

namespace ViudaNegra;

/// <summary>
/// Leaves a cover picture and a short description beside a caught model, using the file names most programs look for:
/// "model.preview.png" and "model.json" with a "description" in it. Never replaces a file that's already there.
/// </summary>
public static class Sidecar
{
    private static readonly string[] Pictures = [".preview.png", ".preview.jpg", ".preview.jpeg", ".png", ".jpg", ".jpeg", ".thumb.jpg", ".thumb.png"];
    private static readonly string[] Details = [".json", ".cm-info.json", ".civitai.info", ".swarm.json"];

    private static string Stem(string file) => Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file));
    private static bool Any(string stem, string[] endings) => endings.Any(e => File.Exists(stem + e));

    /// <summary>The picture and details files beside a model, each with the name it needs if the model moves.</summary>
    public static List<(string Old, string New)> Beside(string from, string to) =>
        Pictures.Concat(Details).Where(e => File.Exists(Stem(from) + e)).Select(e => (Stem(from) + e, Stem(to) + e)).ToList();

    public static bool Missing(string file) => !Any(Stem(file), Pictures) || !Any(Stem(file), Details);

    /// <summary>True when something is missing, or when our picture was added after the model's date, so other programs may not have noticed it.</summary>
    public static bool Unfinished(string file)
    {
        if (Missing(file)) return true;
        try
        {
            string about = Stem(file) + ".json";
            return File.Exists(about) && new FileInfo(about).Length < 20_000 && File.ReadAllText(about).Contains("Caught by Viuda Negra.")
                && File.GetLastWriteTimeUtc(about) > File.GetLastWriteTimeUtc(file).AddSeconds(10);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Sets the model's date to now. Mantis, SwarmUI and others only read a model again when its date changes. Nothing inside the file changes.</summary>
    public static bool Touch(string file)
    {
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The card the page drew for this model, as sent with the request. Null if it isn't a proper picture.</summary>
    public static byte[]? Card(string? sent)
    {
        if (sent is null || sent.Length > 3_000_000) return null;
        try { return Convert.FromBase64String(sent) is { } b && HuggingFace.IsPicture(b) ? b : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>Best effort. A missing picture is never a reason to fail a catch. Says what went wrong, or null when all is well.</summary>
    public static async Task<string?> Write(string file, ModelDetails page, byte[]? card)
    {
        string stem = Stem(file);
        try
        {
            if (!Any(stem, Details))
            {
                string name = page.Summary.Id.Split('/')[^1], owner = page.Summary.Id.Contains('/') ? page.Summary.Id.Split('/')[0] : "";
                string about = $"{name}{(owner == "" ? "" : " by " + owner)}. From https://huggingface.co/{page.Summary.Id}"
                    + (page.License == "" ? "" : $". Licence: {page.License}") + ". Caught by Viuda Negra.";
                // Kept to these two entries on purpose: some programs mix this file into the model's own header.
                await File.WriteAllTextAsync(stem + ".json", JsonSerializer.Serialize(
                    new { description = about, source = $"https://huggingface.co/{page.Summary.Id}" }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            }
            if (!Any(stem, Pictures) && (await HuggingFace.Cover(page) ?? card) is { } picture)
                await File.WriteAllBytesAsync(stem + (picture[0] == 0x89 ? ".preview.png" : ".preview.jpg"), picture);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Couldn't save the picture and details in {Path.GetDirectoryName(file)}. {e.Message}";
        }
        return Any(stem, Pictures) ? null : "The details were saved, but there was no picture to save.";
    }
}
