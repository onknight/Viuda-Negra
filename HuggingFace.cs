using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ViudaNegra;

public record ModelSummary(string Id, string Task, long Downloads, long Likes, double Trending, string Created, bool Gated, bool ComfyFiles, string BaseModel = "", bool AddOn = false,
    bool Quantized = false, bool Gguf = false, bool BaseGuessed = false);

/// <summary>One thing to download. A model split into parts counts as one, with the sizes added up.</summary>
public record ModelFile(string Path, long Size, int Parts, string Kind, bool DiffusersSet, string Sha = "");

public record ModelDetails(ModelSummary Summary, List<ModelFile> Files, int UnsafeFiles, string License, List<string> Pictures);

/// <summary>A problem worth showing to the person in plain words.</summary>
public class HubException(string message) : Exception(message);

/// <summary>Reads Hugging Face's public API. Nothing about this PC is sent, only the search itself.</summary>
public static class HuggingFace
{
    private static readonly string Site = Environment.GetEnvironmentVariable("VIUDA_HF") ?? "https://huggingface.co";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly SemaphoreSlim Lanes = new(6);
    private static readonly ConcurrentDictionary<string, (DateTime When, ModelDetails Details)> Cache = new();

    static HuggingFace() => Http.DefaultRequestHeaders.UserAgent.ParseAdd($"ViudaNegra/{AppInfo.Version}");

    // ---- Search ----

    public static async Task<List<ModelSummary>> Search(ModelType? type, string words, string sort, int limit)
    {
        string common = $"/api/models?full=true&limit={limit}&sort={sort}";
        if (words != "") common += "&search=" + Uri.EscapeDataString(words);

        var asks = new List<Task<List<ModelSummary>>>();
        if (type is null) asks.Add(List(common));
        else
        {
            asks.AddRange(type.Tasks.Select(t => List($"{common}&pipeline_tag={t}")));
            asks.AddRange(type.Tags.Select(t => List($"{common}&filter={t}")));
            // Many ready-made ComfyUI pages carry no type at all, so a typed-in name also brings those back.
            if (words != "") asks.Add(Unlabelled(common));
        }
        var found = (await Task.WhenAll(asks)).SelectMany(x => x);

        var pins = new List<ModelSummary>();
        if (words.Contains('/') && GoodId(words)) // a full name goes straight to that page
            try { pins.Add((await Details(words)).Summary); } catch (HubException) { }
        if (type is not null && words == "")
            foreach (string id in type.Pins)
                try { pins.Add((await Details(id)).Summary); } catch (HubException) { } // a pinned page may be gone

        IOrderedEnumerable<ModelSummary> sorted = sort switch
        {
            "downloads" => found.OrderByDescending(m => m.Downloads),
            "createdAt" => found.OrderByDescending(m => m.Created, StringComparer.Ordinal),
            _ => found.OrderByDescending(m => m.Trending),
        };
        return pins.Concat(sorted).DistinctBy(m => m.Id).Take(limit).ToList();
    }

    private static async Task<List<ModelSummary>> List(string address)
    {
        using var json = await Get(address);
        return json.RootElement.EnumerateArray().Select(Summary).ToList();
    }

    private static async Task<List<ModelSummary>> Unlabelled(string address) =>
        (await List(address)).Where(m => m.Task == "").ToList();

    private static ModelSummary Summary(JsonElement m)
    {
        string id = Text(m, "id");
        var tags = m.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        bool gated = m.TryGetProperty("gated", out var g) && g.ValueKind is JsonValueKind.String or JsonValueKind.True;
        return new ModelSummary(id, Text(m, "pipeline_tag"), (long)Number(m, "downloads"), (long)Number(m, "likes"),
            Number(m, "trendingScore"), Text(m, "createdAt"), gated,
            id.StartsWith("Comfy-Org/") || tags.Contains("comfyui") || tags.Contains("diffusion-single-file"),
            tags.Select(x => Regex.Match(x, @"^base_model:([\w.\-]+/[\w.\-]+)$")).FirstOrDefault(x => x.Success)?.Groups[1].Value ?? "",
            tags.Any(x => x is "lora" or "adapter" || x.StartsWith("base_model:adapter:")),
            tags.Any(x => x.StartsWith("base_model:quantized:")), tags.Contains("gguf"));
    }

    // ---- One model's files ----

    public static bool GoodId(string id) => Regex.IsMatch(id, @"^[\w.\-]+(/[\w.\-]+)?$") && !id.Contains("..");

    public static async Task<ModelDetails> Details(string id)
    {
        if (Cache.TryGetValue(id, out var kept) && DateTime.UtcNow - kept.When < TimeSpan.FromMinutes(10)) return kept.Details;
        using var json = await Get($"/api/models/{id}?blobs=true");
        var files = new List<(string Path, long Size)>();
        var prints = new Dictionary<string, string>();
        if (json.RootElement.TryGetProperty("siblings", out var list))
            foreach (var f in list.EnumerateArray())
            {
                long size = (long)Number(f, "size");
                if (size == 0 && f.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object) size = (long)Number(lfs, "size");
                files.Add((Text(f, "rfilename"), size));
                if (f.TryGetProperty("lfs", out var l) && l.ValueKind == JsonValueKind.Object)
                {
                    string sha = Text(l, "sha256") is { Length: > 0 } a ? a : Text(l, "oid");
                    if (Regex.IsMatch(sha, "^[0-9a-fA-F]{64}$")) prints[Text(f, "rfilename")] = sha;
                }
            }
        var summary = Summary(json.RootElement);
        if (summary.BaseModel == "")
        {
            string guess = BaseModels.Guess(id + " " + string.Join(' ', files.Select(f => f.Path)));
            if (guess != "" && guess != id) summary = summary with { BaseModel = guess, BaseGuessed = true };
        }
        bool pictures = summary.Task is not ("text-generation" or "image-text-to-text" or "text-to-speech" or "text-to-audio");
        var details = new ModelDetails(summary, Sort(files, summary.AddOn, pictures).Select(f => f with { Sha = prints.GetValueOrDefault(f.Path, "") }).ToList(), files.Count(f => IsOldFormat(f.Path)),
            json.RootElement.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
                ? tags.EnumerateArray().Select(t => t.GetString() ?? "").FirstOrDefault(t => t.StartsWith("license:"))?["license:".Length..] ?? "" : "",
            tags.ValueKind == JsonValueKind.Array && tags.EnumerateArray().Any(t => t.GetString() is "not-for-all-audiences" or "nsfw") ? []
                // Only pictures that sound like a showpiece. Pages are full of charts, logos and QR codes too.
                : files.Where(f => f.Size is > 0 and <= BiggestPicture && Has(f.Path, @"\.(png|jpe?g)$") && Has(f.Path, "sample|example|preview|cover|teaser|demo|showcase|hero|thumb")
                    && !Has(f.Path, "bench|chart|graph|qr|logo|spec|compar|workflow|diagram")).Select(f => f.Path).ToList());
        Cache[id] = (DateTime.UtcNow, details);
        return details;
    }

    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
    private static bool IsOldFormat(string path) => Has(path, @"\.(ckpt|pt|pth|bin)$"); // can hide harmful code, so never offered

    /// <summary>Keeps safe model files, joins split parts, and works out what each one is.</summary>
    public static List<ModelFile> Sort(List<(string Path, long Size)> all, bool addOnPage = false, bool pictures = true)
    {
        var setFolders = all.Where(f => f.Path.EndsWith("model_index.json"))
            .Select(f => f.Path[..^"model_index.json".Length]).ToList();

        var files = all
            .Where(f => f.Size > 0 && Has(f.Path, @"\.(safetensors|gguf)$"))
            .GroupBy(f => Regex.Replace(f.Path, @"-\d{5}-of-\d{5}(?=\.\w+$)", ""))
            .Select(g =>
            {
                bool inSet = setFolders.Any(s => g.Key.StartsWith(s) && g.Key[s.Length..].Contains('/'))
                    || Has(g.Key, @"(^|/)diffusion_pytorch_model[^/]*$");
                long size = g.Sum(f => f.Size);
                return new ModelFile(g.Key, size, g.Count(), Kind(g.Key, size, pictures), inSet);
            }).ToList();

        // On a page of add-ons, only a really big file could be a whole model with the add-on already mixed in.
        if (addOnPage) files = files.Select(f => f.Kind == "model" && f.Size < 10_000_000_000 ? f with { Kind = "adapter" } : f).ToList();

        // Tiny leftovers beside a big model aren't the model.
        long biggest = files.Where(f => f.Kind == "model").Select(f => f.Size).DefaultIfEmpty().Max();
        return files.Select(f => f.Kind == "model" && f.Size < 1_000_000_000 && f.Size < biggest / 10 ? f with { Kind = "addon" } : f)
            .OrderBy(f => f.Path.Count(c => c == '/')).ThenByDescending(f => f.Size).ToList();
    }

    private static string Kind(string path, long size, bool pictures)
    {
        string folder = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
        string name = path[(folder.Length == 0 ? 0 : folder.Length + 1)..];
        if (Has(path, @"(?<![a-z])loras?(?![a-z])")) return "lora";
        if (Has(folder, @"text_encoder|image_encoder|(^|/)clip") || Has(name, @"^(t5xxl|umt5|clip_[lg])|text_encoder|mmproj")) return "encoder";
        // On picture and video pages, a language model is there to read the prompt.
        if (pictures && Has(name, @"^(gemma|umt5|t5[-_]|llama|mistral|ministral|qwen(?![-_ ]?image))")) return "encoder";
        if (Has(folder, @"vae(?![a-z])") || (size < 2_000_000_000 && Has(name, @"(?<![a-z])(vae|ae)(?![a-z])"))) return "vae";
        if (Has(path, @"upscal|controlnet|model_patches|ip[-_]?adapter|calibration|optimizer|safety_checker|training")) return "addon";
        if (Has(path, @"(?<![a-z])adapters?(?![a-z])")) return "adapter";
        return "model";
    }

    // ---- Getting files ----

    // No overall time limit here, since a big file can take hours. Stalls are watched for while reading.
    private static readonly HttpClient Files = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpRequestMessage Ask(string id, string path, long from, long? to)
    {
        string address = $"{Site}/{id}/resolve/main/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}";
        var ask = new HttpRequestMessage(HttpMethod.Get, address);
        ask.Headers.UserAgent.ParseAdd($"ViudaNegra/{AppInfo.Version}");
        if (from > 0 || to is not null) ask.Headers.Range = new RangeHeaderValue(from, to);
        // Goes to Hugging Face only: .NET drops it when the site passes us on to its file servers.
        if (Settings.Current.Token is { Length: > 0 } token) ask.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return ask;
    }

    public static async Task<HttpResponseMessage> File(string id, string path, long from, CancellationToken stop, long? to = null)
    {
        using var ask = Ask(id, path, from, to);
        var answer = await Files.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, stop);
        if (answer.IsSuccessStatusCode) return answer;
        var code = answer.StatusCode;
        answer.Dispose();
        throw code switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new HubException(Settings.Current.Token is { Length: > 0 }
                ? "Hugging Face says no. Open the model's page, accept its terms with the same account as your token, then try again."
                : "This model needs approval. Accept its terms on its Hugging Face page, then add your token under Model folder at the top."),
            HttpStatusCode.NotFound => new HubException("That file isn't on Hugging Face any more."),
            HttpStatusCode.TooManyRequests => new HubException("Hugging Face is asking us to slow down. Wait about five minutes, then try again."),
            >= HttpStatusCode.InternalServerError => new HttpRequestException("server trouble"),
            _ => new HubException($"Hugging Face had a problem (error {(int)code})."),
        };
    }

    /// <summary>Reads just the index at the start of a safetensors file. Empty if it can't be read.</summary>
    public static async Task<string> Index(string id, string path)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            async Task<byte[]> Piece(long from, int count)
            {
                using var answer = await File(id, path, from, limit.Token, from + count - 1);
                if (answer.StatusCode != HttpStatusCode.PartialContent) throw new HubException("no pieces");
                var bytes = new byte[count];
                await using var s = await answer.Content.ReadAsStreamAsync(limit.Token);
                await s.ReadExactlyAsync(bytes, limit.Token);
                return bytes;
            }
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(await Piece(0, 8));
            return length is 0 or > 20_000_000 ? "" : Encoding.UTF8.GetString(await Piece(8, (int)length));
        }
        catch (Exception e) when (e is HubException or HttpRequestException or IOException or OperationCanceledException) { return ""; }
    }

    private const int BiggestPicture = 8_000_000;

    /// <summary>A still picture from the model's own page, or null. Adult pages are left out, so the drawn card is used instead.</summary>
    public static async Task<byte[]?> Cover(ModelDetails page)
    {
        foreach (string path in page.Pictures.Take(3))
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var answer = await File(page.Summary.Id, path, 0, limit.Token);
                await using var from = await answer.Content.ReadAsStreamAsync(limit.Token);
                using var to = new MemoryStream();
                var buffer = new byte[65536];
                for (int n; to.Length <= BiggestPicture && (n = await from.ReadAsync(buffer, limit.Token)) > 0;) to.Write(buffer, 0, n);
                if (IsPicture(to.ToArray())) return to.ToArray();
            }
            catch (Exception e) when (e is HubException or HttpRequestException or IOException or OperationCanceledException) { }
        return null;
    }

    /// <summary>A real PNG or JPEG of a sensible size, going by what's inside and not by its name.</summary>
    public static bool IsPicture(byte[] b) => b.Length is > 8 and <= BiggestPicture
        && (b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' || b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF);

    // ---- Talking to the site ----

    private static async Task<JsonDocument> Get(string address)
    {
        await Lanes.WaitAsync();
        try
        {
            using var answer = await Http.GetAsync(Site + address);
            if (answer.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HubException("Hugging Face is asking us to slow down. Wait about five minutes, then try again.");
            if (answer.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new HubException("Hugging Face won't show this model.");
            if (!answer.IsSuccessStatusCode)
                throw new HubException($"Hugging Face had a problem (error {(int)answer.StatusCode}). Try again in a minute.");
            return await JsonDocument.ParseAsync(await answer.Content.ReadAsStreamAsync());
        }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw new HubException("Couldn't reach Hugging Face. Check your internet connection."); }
        catch (OperationCanceledException) { throw new HubException("Hugging Face took too long to answer. Try again."); }
        catch (JsonException) { throw new HubException("Hugging Face sent back something unexpected. Try again in a minute."); }
        finally { Lanes.Release(); }
    }

    private static string Text(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static double Number(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}

public record FileAnswer(string Path, long Size, int Parts, string Kind, bool DiffusersSet, string Level, string Reason, string Format, bool Have);
public record ModelAnswer(string Id, string Level, string Headline, string Why, string Also, string BaseModel, string? BaseHere, string? BestPath, List<FileAnswer> Files, int UnsafeFiles,
    Partner? RunsWith = null, bool BaseGuessed = false, double HeadroomGb = 2);

/// <summary>Puts the files and this PC together to give each model its thread.</summary>
public static class ModelJudge
{
    public static ModelAnswer Judge(ModelDetails model, ModelType? type, HardwareScan pc, string? models = null, double maxGb = 0)
    {
        var types = Rules.Types();
        type ??= types.FirstOrDefault(t => t.Tasks.Contains(model.Summary.Task));
        double headroom = type?.HeadroomGb ?? 2;
        var formats = Rules.Formats();

        var files = model.Files.Select(f =>
        {
            var fit = FitChecker.Check(f.Path, f.Size, f.Kind == "model" ? headroom : 0.5, pc, formats);
            return new FileAnswer(f.Path, f.Size, f.Parts, f.Kind, f.DiffusersSet, fit.Level, fit.Reason, fit.Format,
                f.Parts == 1 && ModelFolders.Have(models, f.Path.Split('/')[^1], f.Size));
        }).ToList();

        // A size limit is about the model itself. Its text encoder and VAE stay listed, since it can't run without them.
        if (maxGb > 0)
        {
            static bool Sized(FileAnswer f) => f.Kind is "model" or "adapter" or "lora";
            bool hadModel = files.Any(f => f.Kind == "model"), hadAny = files.Any(Sized);
            files = files.Where(f => !Sized(f) || f.Size <= maxGb * 1e9).ToList();
            if (hadModel ? !files.Any(f => f.Kind == "model") : hadAny && !files.Any(Sized))
                return new ModelAnswer(model.Summary.Id, "big", "Bigger than your limit", "", "", "", null, null, files, model.UnsafeFiles);
        }

        // Ready-to-use single files count first; a Diffusers folder set only counts when there is nothing else.
        var main = files.Where(f => f.Kind == "model" && !f.DiffusersSet).ToList();
        if (main.Count == 0) main = files.Where(f => f.Kind == "model").ToList();

        string baseId = model.Summary.BaseModel, baseName = baseId.Split('/')[^1];
        string? baseHere = models is null || baseName == "" ? null : ModelFolders.HaveModelLike(models, baseName);

        // LoRAs and adapters change another model. They can't make anything alone, so they never get a green thread.
        if (main.Count == 0 && files.Any(f => f.Kind is "adapter" or "lora"))
            return new ModelAnswer(model.Summary.Id, "addon", baseName == "" ? "Needs another model to run" : $"Needs {baseName} to run",
                "This is an add-on. It can't run by itself.", "", baseId, baseHere, null, files, model.UnsafeFiles);

        if (main.Count == 0)
            return new ModelAnswer(model.Summary.Id, "none",
                files.Count > 0 ? "Helper files only, no main model here"
                : model.UnsafeFiles > 0 ? "Only has older file types that aren't safe to offer" : "No model files here", "", "", baseId, baseHere, null, files, model.UnsafeFiles);

        // The biggest version that fits is usually the best quality; if none fit, the smallest spills least.
        // Plain versions come before special-purpose ones, and a quick "distilled" one wins a tie.
        static bool Special(FileAnswer f) => Regex.IsMatch(f.Path.Split('/')[^1], @"(?<![a-z])(fun|control|inpaint|vace|animate|camera|s2v|edit|relight|refiner|upscal\w*)(?![a-z])", RegexOptions.IgnoreCase);
        static bool Quick(FileAnswer f) => Regex.IsMatch(f.Path, "distill|turbo|lightning", RegexOptions.IgnoreCase);
        var best = main.Where(f => f.Level == "green" && f.Parts == 1 || f.Level == "green" && main.All(m => m.Parts > 1))
                .OrderBy(Special).ThenByDescending(f => f.Size / 50_000_000).ThenByDescending(Quick).FirstOrDefault()
            ?? main.Where(f => f.Level == "yellow").OrderBy(Special).ThenBy(f => f.Size / 50_000_000).ThenByDescending(Quick).FirstOrDefault()
            ?? main.Where(f => f.Level == "green").MaxBy(f => f.Size);
        string headline = best?.Level switch
        {
            "green" => "Fits your card",
            "yellow" => "Spills into RAM, slower",
            _ => "Won't run on this hardware",
        };
        return new ModelAnswer(model.Summary.Id, best?.Level ?? "red", headline,
            (best ?? main.MinBy(f => f.Size))!.Reason, Also(type, main, files, model.Summary), baseId, baseHere, best?.Path, files, model.UnsafeFiles, HeadroomGb: headroom);
    }

    /// <summary>An add-on is only as good as the model it needs, so that model gets checked on this PC too.</summary>
    public static async Task<ModelAnswer> JudgeWithPartner(ModelDetails model, ModelType? type, HardwareScan pc, string? models, double maxGb)
    {
        var answer = Judge(model, type, pc, models, maxGb);
        if (answer.Level != "addon" || answer.BaseModel == "") return answer;
        answer = answer with { BaseGuessed = model.Summary.BaseGuessed };
        var (known, best) = await BaseModels.Find(answer.BaseModel, type, pc);
        if (best is not null) return answer with { RunsWith = best };
        return !known ? answer : answer with
        {
            Level = "red", Headline = "Won't run on this hardware",
            Why = $"It needs {answer.BaseModel.Split('/')[^1]}, and no version of that we found will run on this PC.",
        };
    }

    /// <summary>Video models come without their text encoder and VAE, and so do GGUF and diffusion_models files.</summary>
    private static string Also(ModelType? type, List<FileAnswer> main, List<FileAnswer> files, ModelSummary page)
    {
        if (type?.Key is not ("video" or "video-sound" or "image") || main.All(f => f.DiffusersSet)) return "";
        if (!page.ComfyFiles && !page.Gguf && page.Quantized) return "This page isn't marked for ComfyUI, so it may need its own program. Check its page first.";
        bool encoder = files.Any(f => f.Kind == "encoder" && !f.DiffusersSet), vae = files.Any(f => f.Kind == "vae" && !f.DiffusersSet);
        if (encoder && vae) return "Also needs a text encoder and a VAE. Both are in the list below.";
        bool bare = main.Any(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || f.Path.Contains("diffusion_models/"));
        if (!bare && !encoder && !vae) return ""; // could be an all-in-one checkpoint; catching it checks for sure
        return encoder ? "Also needs a VAE, which isn't on this page." : vae ? "Also needs a text encoder, which isn't on this page."
            : "Also needs a text encoder and a VAE, which aren't on this page.";
    }
}
