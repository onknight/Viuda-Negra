using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ViudaNegra;

public record BaseRule(string Match, string Base);

/// <summary>The version of a base model that runs best on this PC.</summary>
public record Partner(string Id, string File, long Size, string Level);

/// <summary>For an add-on: which model it belongs to, and whether any version of that model runs here.</summary>
public static class BaseModels
{
    private static readonly ConcurrentDictionary<string, (DateTime When, Lazy<Task<(bool Known, Partner? Best)>> Look)> Cache = new();

    /// <summary>For pages that don't say. Goes by the names on the page.</summary>
    public static string Guess(string text) =>
        Rules.Bases().FirstOrDefault(r => Regex.IsMatch(text, r.Match, RegexOptions.IgnoreCase))?.Base ?? "";

    /// <summary>Known is false when Hugging Face couldn't tell us, so nobody gets a wrong "won't run".</summary>
    public static Task<(bool Known, Partner? Best)> Find(string baseId, ModelType? type, HardwareScan pc)
    {
        string key = $"{baseId}|{type?.Key}|{pc.MainCard?.Name}|{pc.MainCard?.VramBytes}|{pc.RamBytes}";
        if (Cache.TryGetValue(key, out var kept) && DateTime.UtcNow - kept.When < TimeSpan.FromMinutes(10)
            && !(kept.Look.IsValueCreated && kept.Look.Value.IsCompletedSuccessfully && !kept.Look.Value.Result.Known)) return kept.Look.Value;
        var fresh = (DateTime.UtcNow, new Lazy<Task<(bool, Partner?)>>(() => Look(baseId, type, pc)));
        return Cache.AddOrUpdate(key, fresh, (_, now) => now == kept ? fresh : now).Look.Value;
    }

    private static async Task<(bool, Partner?)> Look(string baseId, ModelType? type, HardwareScan pc)
    {
        string name = baseId.Split('/')[^1];
        try
        {
            var others = (await HuggingFace.Search(null, name, "downloads", 20)).Where(m => m.Id != baseId && !m.AddOn
                && (m.ComfyFiles || m.Gguf)
                && (m.BaseModel == baseId && (m.Quantized || m.Id.StartsWith("Comfy-Org/")) || m.Id.Split('/')[^1].Equals(name, StringComparison.OrdinalIgnoreCase)))
                .Take(7).Select(m => m.Id);

            var answers = await Task.WhenAll(others.Prepend(baseId).Select(async id =>
            {
                try { return ModelJudge.Judge(await HuggingFace.Details(id), type, pc); }
                catch (HubException) { return null; }
            }));
            var judged = answers.Where(a => a?.Level is "green" or "yellow" or "red").Select(a => a!).ToList();
            if (judged.Count == 0) return (false, null);

            var best = judged.Where(a => a.BestPath is not null)
                .Select(a => (a.Id, a.Level, File: a.Files.First(f => f.Path == a.BestPath)))
                .OrderBy(x => x.File.DiffusersSet).ThenBy(x => x.Level != "green")
                .ThenByDescending(x => x.Level == "green" ? x.File.Size : -x.File.Size).ToList();
            return (true, best.Count == 0 ? null : new Partner(best[0].Id, best[0].File.Path.Split('/')[^1], best[0].File.Size, best[0].Level));
        }
        catch (HubException) { return (false, null); }
    }
}
