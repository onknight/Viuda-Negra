using System.Text.RegularExpressions;

namespace ViudaNegra;

public record KitRule(string Match, string[] Pages, bool Sound = false, string? Encoder = null, string? Vae = null, string? Upscaler = null);

public record KitOption(string Id, string Path, string Name, long Size, string Level, string Reason, bool Gated, bool Have, string Place, string PlacePath, bool Bare = false, List<string>? Copies = null, string Tidy = "");

/// <summary>One thing the set needs. Options are in order, best first. No options means it couldn't be found.</summary>
public record KitItem(string Role, List<KitOption> Options);

public record Kit(string? Models, long Free, bool HasToken, List<KitItem> Items, string Note, string? Problem,
    long Vram = 0, long Ram = 0, double HeadroomGb = 0, List<Tip>? Tips = null);

/// <summary>Works out the whole set of files a model needs, so nobody has to know what a VAE is.</summary>
public static class KitMaker
{
    private static bool Has(string text, string? pattern) => pattern is not null && Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
    private static string NameOf(string path) => path.Split('/')[^1];

    public static async Task<Kit> Make(string id, string path, ModelType? type, HardwareScan pc)
    {
        string? models = ModelFolders.Current().Path;
        bool token = Settings.Current.Token is { Length: > 0 };
        if (models is null) return new Kit(null, 0, token, [], "", "No models folder found yet. Choose one under Model folder at the top.");
        long free = ModelFolders.FreeSpace(models);
        var places = ModelFolders.Places(models).ToDictionary(p => p.Key);

        var page = await HuggingFace.Details(id);
        var answer = ModelJudge.Judge(page, type, pc, models);
        var main = answer.Files.FirstOrDefault(f => f.Path == path) ?? throw new HubException("That file isn't on Hugging Face any more.");
        var plan = await Catcher.Prepare(id, path);

        // Only for the version being looked at, since that's the one we know the right folder for.
        string Plan(FileAnswer f, List<string> copies)
        {
            if (f.Path != path) return "";
            var wrong = Tidy.OutOfPlace(models, copies, plan.Best);
            return wrong.Count == 0 ? ""
                : wrong.Count < copies.Count ? $"There's an extra copy in {Path.GetDirectoryName(wrong[0])}, and other programs may use that one by mistake. We'll set it aside in {Tidy.Aside(models)}. Nothing gets deleted."
                : $"It's in the wrong folder. We'll move it to {places[plan.Best].Path}.";
        }

        KitOption Option(string pageId, bool gated, FileAnswer f, string place)
        {
            var copies = f.Have ? ModelFolders.Copies(models, NameOf(f.Path), f.Size) : [];
            return new(pageId, f.Path, NameOf(f.Path), f.Size, f.Level, f.Reason, gated, f.Have, place, places[place].Path,
                f.Kind == "model" && plan.Best != "llm" && (copies.Any(Sidecar.Unfinished) || Plan(f, copies) != ""), copies.Select(c => Path.GetDirectoryName(c)!).ToList(), Plan(f, copies));
        }

        // ---- the model itself: the one asked for first, then the page's other versions ----
        var items = new List<KitItem>
        {
            new("Main model", answer.Files.Where(f => f.Kind == "model" && Usable(f)).OrderByDescending(f => f.Path == path)
                .Select(f => Option(id, page.Summary.Gated, f, plan.Best)).ToList()),
        };
        if (items[0].Options.Count == 0) return new Kit(models, free, token, [], "", plan.Problem ?? "This file won't run on this PC.");

        // Some models work as a pair, one for each half of the job.
        if (Has(NameOf(path), "high_noise|low_noise|highnoise|lownoise"))
        {
            string Swap(string p) => Regex.Replace(p, "high|low", m => m.Value.ToLowerInvariant() == "high" ? "low" : "high", RegexOptions.IgnoreCase);
            string twin = Swap(NameOf(path));
            var other = answer.Files.Where(f => NameOf(f.Path).Equals(twin, StringComparison.OrdinalIgnoreCase) && Usable(f)).ToList();
            items.Add(new KitItem("Second half of the model", other.Select(f => Option(id, page.Summary.Gated, f, plan.Best)).ToList()));
        }

        bool video = type?.Key is "video" or "video-sound" || page.Summary.Task.EndsWith("-video");
        var tips = video ? VideoTips.For($"{id} {path} {page.Summary.BaseModel}", main.Level, pc.MainCard?.VramBytes ?? 0) : [];

        if (plan.Best == "checkpoint") return new Kit(models, free, token, items, "This one file has everything inside. You don't need anything else.", null, Tips: tips);
        if (plan.Best == "llm") return new Kit(models, free, token, items, "Language models run in their own programs, such as LM Studio or Ollama, not in Mantis or ComfyUI.", null);
        bool visual = type?.Key is "video" or "video-sound" or "image" || page.Summary.Task.EndsWith("-video") || page.Summary.Task.EndsWith("-image");
        if (!visual) return new Kit(models, free, token, items, "Check the model's page for anything else it needs. We can't tell for this kind yet.", null);

        // ---- the helpers: this page first, then the page known to have them ----
        string about = $"{id} {path} {page.Summary.BaseModel}";
        var rule = Rules.Kits().FirstOrDefault(r => Has(about, r.Match));
        var shelves = new List<(string Id, bool Gated, List<FileAnswer> Files)> { (id, page.Summary.Gated, answer.Files) };
        foreach (string other in rule?.Pages ?? [])
            if (other != id)
                try
                {
                    var d = await HuggingFace.Details(other);
                    shelves.Add((other, d.Summary.Gated, ModelJudge.Judge(d, type, pc, models).Files));
                }
                catch (HubException) { }

        List<KitOption> Helpers(string kind, string place, Func<string, bool> fits) => shelves
            .SelectMany((s, i) => s.Files.Where(f => f.Kind == kind && Usable(f) && fits(NameOf(f.Path))).Select(f => (Shelf: i, Option: Option(s.Id, s.Gated, f, place))))
            .OrderByDescending(x => x.Option.Have)
            // Ready to go beats needing approval, a clean fit beats spilling, and this page beats another.
            .ThenBy(x => (x.Option.Gated && !token ? 2 : 0) + (x.Option.Level == "green" ? 0 : 1))
            .ThenBy(x => x.Shelf)
            .ThenBy(x => x.Option.Level == "green" ? -x.Option.Size : x.Option.Size)
            .Select(x => x.Option).DistinctBy(o => o.Name).ToList();

        // Text encoders: one of each family the page holds, since some models read the prompt with two.
        var encoders = Helpers("encoder", "encoder", n => !Has(n, "mmproj|vision") && (rule?.Encoder is null || Has(n, rule.Encoder)));
        if (encoders.Count == 0) items.Add(new KitItem("Text encoder", []));
        foreach (var family in encoders.GroupBy(o => Family(o.Name))) items.Add(new KitItem("Text encoder", family.ToList()));

        // VAEs: one for the picture and, when the model makes sound, one for that.
        bool Sound(string n) => Has(n, "audio");
        var picture = Helpers("vae", "vae", n => !Sound(n) && !Has(n, @"(?<![a-z])tae") && (rule?.Vae is null || Has(n, rule.Vae)));
        // The plainest name is the standard one; extra words mean a special version.
        if (picture.Count > 1)
        {
            int Special(KitOption o) => Has(o.Name, "video") || !picture.Any(p => Has(p.Name, "video")) ? 0 : 1;
            picture = picture.OrderByDescending(o => o.Have).ThenBy(o => o.Gated && !token).ThenBy(Special).ThenBy(o => Has(o.Name, @"conv(?!rot)|tiny|small")).ToList();
        }
        items.Add(new KitItem("VAE, turns it into pictures", picture));
        var sound = Helpers("vae", "vae", Sound);
        if (rule?.Sound == true || sound.Count > 0) items.Add(new KitItem("Sound VAE", sound));

        if (rule?.Upscaler is not null)
        {
            var up = Helpers("addon", "latent-upscale", n => Has(n, rule.Upscaler));
            if (up.Count > 0) items.Add(new KitItem("Upscaler, used by the standard workflow", up));
        }

        string note = rule is null ? "This is our best guess from the page. If it doesn't work, check the model's page."
            : "This is the usual set for this model.";
        if (path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) note += " GGUF files also need the ComfyUI-GGUF extension in ComfyUI.";
        return new Kit(models, free, token, items, note, plan.Problem, pc.MainCard?.VramBytes ?? 0, pc.RamBytes, answer.HeadroomGb, tips);
    }

    private static bool Usable(FileAnswer f) => f.Level != "red" && f.Parts == 1 && !f.DiffusersSet;

    private static string Family(string name)
    {
        var known = Regex.Match(name, @"clip_?l|clip_?g|umt5|t5|gemma|qwen|llama|mistral|ministral|byt5|clip", RegexOptions.IgnoreCase);
        return known.Success ? known.Value.ToLowerInvariant().Replace("_", "") : "other";
    }

    /// <summary>Adds the cover picture and description to models that were here already.</summary>
    public static async Task<List<string>> AddDetails(List<(string Id, string Path, string Place, byte[]? Card)> wanted)
    {
        string? models = ModelFolders.Current().Path;
        var done = new List<string>(); // what was moved, in words
        var problems = new List<string>();
        foreach (var w in wanted)
        {
            var page = await HuggingFace.Details(w.Id);
            var file = page.Files.FirstOrDefault(f => f.Path == w.Path);
            var copies = file is null ? [] : ModelFolders.Copies(models, NameOf(w.Path), file.Size);
            if (copies.Count == 0)
            {
                problems.Add($"Couldn't find {NameOf(w.Path)} in your models folder.");
                continue;
            }
            var moved = Tidy.Move(models!, copies, w.Place);
            if (moved.Count > 0)
            {
                done.AddRange(moved);
                copies = ModelFolders.Copies(models, NameOf(w.Path), file!.Size);
            }
            // Every copy gets one, since there's no telling which copy another program will show.
            foreach (string here in copies)
            {
                string? problem = await Sidecar.Write(here, page, w.Card);
                if (!Sidecar.Touch(here)) problem = $"{problem} The model file's date couldn't be changed, so your other programs may not notice the picture.".Trim();
                if (problem is not null) problems.Add($"{NameOf(w.Path)}: {problem}");
            }
        }
        if (problems.Count > 0) throw new HubException(string.Join(" ", problems));
        return done;
    }

    /// <summary>Starts the whole set, skipping what's already here.</summary>
    public static async Task Start(List<(string Id, string Path, string Place, byte[]? Card)> wanted)
    {
        string models = ModelFolders.Current().Path ?? throw new HubException("Choose a models folder first.");
        long total = 0;
        var need = new List<(string Id, string Path, string Place, byte[]? Card)>();
        foreach (var w in wanted.DistinctBy(w => (w.Id, w.Path)))
        {
            var file = (await HuggingFace.Details(w.Id)).Files.FirstOrDefault(f => f.Path == w.Path) ?? throw new HubException("One of the files isn't on Hugging Face any more.");
            if (ModelFolders.Have(models, NameOf(w.Path), file.Size)) continue;
            total += file.Size;
            need.Add(w);
        }
        if (need.Count == 0) throw new HubException("You already have all of these.");
        if (ModelFolders.FreeSpace(models) < total + 5_000_000_000) throw new HubException($"Not enough room. The set needs {total / 1e9:0.0} GB, plus 5 GB to spare.");
        var problems = new List<string>();
        foreach (var w in need)
            try { await Catcher.Start(w.Id, w.Path, w.Place, w.Card); }
            catch (HubException e) { problems.Add($"{NameOf(w.Path)}: {e.Message}"); }
        if (problems.Count > 0) throw new HubException(string.Join(" ", problems));
    }
}
