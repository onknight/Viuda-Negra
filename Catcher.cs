using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace ViudaNegra;

public record Plan(string Name, long Size, string? Models, List<Place> Places, string Best, long Free, bool Have, string? Problem, string Note = "");

public class Catch(string id, string path, string name, long size, string sha, string folder, bool extras, byte[]? card)
{
    public string Key { get; } = Guid.NewGuid().ToString("N");
    public string Id { get; } = id;
    public string Path { get; } = path;
    public string Name { get; } = name;
    public long Size { get; } = size;
    public string Folder { get; } = folder;
    public string State { get; set; } = "waiting"; // waiting, catching, checking, done, failed, stopped, paused
    public string Note { get; set; } = "";
    public long Done { get; set; }
    public double Speed { get; set; }
    internal string Sha { get; } = sha;
    internal bool Extras { get; } = extras;
    internal byte[]? Card { get; } = card;
    internal CancellationTokenSource Stop { get; set; } = new();
    internal bool Pausing { get; set; }
}

/// <summary>Downloads one file at a time, picks up where it left off, and never replaces a file that's already there.</summary>
public static class Catcher
{
    private const long KeepFree = 5_000_000_000; // never fill the drive to the brim
    private static readonly ConcurrentDictionary<string, Catch> All = new();
    private static readonly List<string> Order = [];
    private static readonly SemaphoreSlim OneAtATime = new(1);

    public static List<Catch> List() { lock (Order) return Order.Select(k => All[k]).Reverse().ToList(); }

    // ---- Before catching ----

    public static async Task<Plan> Prepare(string id, string path)
    {
        var (file, details) = await FileOf(id, path);
        string name = file.Path.Split('/')[^1];
        string? models = ModelFolders.Current().Path;
        if (models is null) return new Plan(name, file.Size, null, [], "", 0, false, "No models folder found yet. Choose one under Model folder at the top.");
        string? problem = file.Parts > 1 ? "This one is split into parts. Catching those comes in a later version."
            : file.DiffusersSet ? "This is part of a Diffusers folder set, not a file you can drop into Mantis or ComfyUI." : null;
        long free = ModelFolders.FreeSpace(models);
        if (problem is null && free < file.Size + KeepFree) problem = $"Not enough room. This needs {Gb(file.Size)}, plus 5 GB to spare, and the drive has {Gb(free)} free.";
        var (best, addOn) = problem is null ? await BestPlace(file, details) : ("diffusion", false);

        string baseName = details.Summary.BaseModel.Split('/')[^1], note = "";
        if (addOn)
        {
            string? here = baseName == "" ? null : ModelFolders.HaveModelLike(models, baseName);
            note = "This is an add-on. It only works together with " + (baseName == "" ? "the model it was made for" : baseName)
                + (here is not null ? $". You have {here}, which looks like it." : baseName == "" ? "." : ", and you don't seem to have that yet.");
            if (file.Kind == "adapter") note += " It may also need its own ComfyUI extension, so check its page first.";
        }
        else if (best == "diffusion") note = "This also needs a text encoder and a VAE before it can run."
            + (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? " GGUF files also need the ComfyUI-GGUF extension." : "");
        return new Plan(name, file.Size, models, ModelFolders.Places(models), best, free, ModelFolders.Have(models, name, file.Size), problem, note);
    }

    private static string Gb(long b) => (b / 1e9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";

    private static async Task<(ModelFile, ModelDetails)> FileOf(string id, string path)
    {
        var details = await HuggingFace.Details(id);
        return (details.Files.FirstOrDefault(f => f.Path == path) ?? throw new HubException("That file isn't on Hugging Face any more."), details);
    }

    /// <summary>Works out the right folder: first from the model page's own folders, then from what the file is.</summary>
    private static async Task<(string Place, bool AddOn)> BestPlace(ModelFile file, ModelDetails details)
    {
        bool addOn = file.Kind is "lora" or "adapter";
        foreach (string part in file.Path.Split('/')[..^1].Reverse())
            if (ModelFolders.KeyFor(part) is string key) return (key, addOn || key is "lora" or "patch" or "controlnet");

        bool language = details.Summary.Task is "text-generation" or "image-text-to-text";
        switch (file.Kind)
        {
            case "lora": case "vae": return (file.Kind, addOn);
            case "adapter": return ("lora", true);
            case "encoder": return (language ? "llm" : "encoder", false);
            case "addon":
                return file.Path.Contains("control", StringComparison.OrdinalIgnoreCase) ? ("controlnet", true)
                    : file.Path.Contains("upscal", StringComparison.OrdinalIgnoreCase) ? ("upscale", false) : ("patch", true);
        }
        if (language) return ("llm", false);
        if (file.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return ("diffusion", false);
        // An all-in-one checkpoint carries its own text encoder and VAE. The file's own index says so.
        string index = await HuggingFace.Index(details.Summary.Id, file.Path);
        if (index.Contains("lora_A.") || index.Contains("lora_down.") || index.Contains("lora_up.")) return ("lora", true); // a LoRA with no hint in its name
        return (index.Contains("first_stage_model.") || index.Contains("cond_stage_model.") || index.Contains("conditioner.embedders")
            || (index.Contains("\"vae.") && index.Contains("\"text_encoder")) ? "checkpoint" : "diffusion", false);
    }

    // ---- Catching ----

    public static async Task Start(string id, string path, string placeKey, byte[]? card = null)
    {
        var plan = await Prepare(id, path);
        if (plan.Problem is not null) throw new HubException(plan.Problem);
        if (plan.Have) throw new HubException("You already have this file.");
        var (file, _) = await FileOf(id, path);
        var place = plan.Places.FirstOrDefault(p => p.Key == placeKey) ?? throw new HubException("Choose a folder first.");
        string name = plan.Name;
        if (name is "" or "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new HubException("That file's name can't be used on this PC.");
        string target = Path.Combine(place.Path, name);
        if (File.Exists(target)) throw new HubException("A different file with this name is already in that folder. It was left alone.");

        var c = new Catch(id, path, name, file.Size, file.Sha, place.Path,
            file.Kind is "model" or "lora" or "adapter" && place.Key != "llm", card);
        lock (Order)
        {
            if (All.Values.Any(x => x.State is "waiting" or "catching" or "checking" or "paused" && Path.Combine(x.Folder, x.Name) == target))
                throw new HubException("That one is already on its way.");
            All[c.Key] = c;
            Order.Add(c.Key);
        }
        _ = Task.Run(() => Run(c, target));
    }

    public static void Stop(string key)
    {
        if (!All.TryGetValue(key, out var c)) return;
        lock (c)
        {
            if (c.State is "waiting" or "catching") { c.Pausing = false; c.Stop.Cancel(); }
            else if (c.State is "paused") { Drop(c); }
        }
    }

    private static void Drop(Catch c)
    {
        c.State = "stopped"; c.Note = "Stopped. Nothing was kept."; c.Speed = 0;
        try { File.Delete(Path.Combine(c.Folder, c.Name) + ".viuda-part"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void Pause(string key)
    {
        if (!All.TryGetValue(key, out var c)) return;
        lock (c) if (c.State is "waiting" or "catching") { c.Pausing = true; c.Stop.Cancel(); }
    }

    public static void Resume(string key)
    {
        if (!All.TryGetValue(key, out var c)) return;
        lock (c)
        {
            if (c.State is not ("paused" or "failed")) return;
            c.Stop = new CancellationTokenSource(); c.Pausing = false; c.State = "waiting"; c.Note = "";
        }
        _ = Task.Run(() => Run(c, Path.Combine(c.Folder, c.Name)));
    }

    private static async Task Run(Catch c, string target)
    {
        string part = target + ".viuda-part";
        bool mine = false;
        try
        {
            await OneAtATime.WaitAsync(c.Stop.Token);
            mine = true;
            c.State = "catching";
            Directory.CreateDirectory(c.Folder);
            if (ModelFolders.FreeSpace(c.Folder) < c.Size + KeepFree - (File.Exists(part) ? new FileInfo(part).Length : 0))
                throw new HubException("The drive doesn't have enough room for this any more.");

            for (int attempt = 1; ; attempt++)
                try { await Fetch(c, part); break; }
                catch (Exception e) when (e is HttpRequestException or HttpIOException or TimeoutException && attempt < 6)
                {
                    c.Note = "Connection dropped. Trying again…";
                    await Task.Delay(TimeSpan.FromSeconds(3 * attempt), c.Stop.Token);
                }

            c.State = "checking"; c.Note = ""; c.Speed = 0;
            if (new FileInfo(part).Length != c.Size || !await SameFile(c, part))
            {
                File.Delete(part);
                throw new HubException("The file arrived damaged, so it was thrown away. Try catching it again.");
            }
            if (c.Extras) await Sidecar.Write(target, await HuggingFace.Details(c.Id), c.Card);
            File.Move(part, target); // refuses to replace an existing file
            if (c.Extras) Sidecar.Touch(target);
            ModelFolders.ForgetShelf();
            c.State = "done"; c.Note = "Caught.";
        }
        catch (OperationCanceledException) when (c.Stop.IsCancellationRequested)
        {
            lock (c)
            {
                if (c.Pausing) { c.State = "paused"; c.Speed = 0; c.Note = "Paused. What you have so far is safe."; }
                else Drop(c);
            }
        }
        catch (HubException e) { c.State = "failed"; c.Note = e.Message; }
        catch (Exception e) when (e is HttpRequestException or HttpIOException or TimeoutException or OperationCanceledException)
        { c.State = "failed"; c.Note = "The connection kept dropping. Press Carry on to pick up from here."; }
        catch (Exception e) { c.State = "failed"; c.Note = "Windows wouldn't save the file: " + e.Message; }
        finally { if (mine) OneAtATime.Release(); }
    }

    private static async Task Fetch(Catch c, string part)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > c.Size) { File.Delete(part); have = 0; }
        c.Done = have;
        if (have == c.Size) return;

        using var answer = await HuggingFace.File(c.Id, c.Path, have, c.Stop.Token);
        if (have > 0 && answer.StatusCode != HttpStatusCode.PartialContent) have = 0; // the site started over, so do the same
        c.Done = have;
        c.Note = "";
        await using var from = await answer.Content.ReadAsStreamAsync(c.Stop.Token);
        await using var to = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);

        var buffer = new byte[1 << 20];
        var clock = Stopwatch.StartNew();
        long mark = c.Done;
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(c.Stop.Token);
            stall.CancelAfter(TimeSpan.FromSeconds(60));
            int n;
            try { n = await from.ReadAsync(buffer, stall.Token); }
            catch (OperationCanceledException) when (!c.Stop.IsCancellationRequested) { throw new TimeoutException(); }
            if (n == 0) break;
            await to.WriteAsync(buffer.AsMemory(0, n), c.Stop.Token);
            c.Done += n;
            if (c.Done > c.Size) throw new HubException("Hugging Face sent more than expected. Try again in a minute.");
            if (clock.ElapsedMilliseconds > 1000)
            {
                c.Speed = (c.Done - mark) / clock.Elapsed.TotalSeconds;
                mark = c.Done; clock.Restart();
            }
        }
        if (c.Done < c.Size) throw new HttpRequestException("cut short");
    }

    /// <summary>Compares the file's fingerprint with the one Hugging Face lists.</summary>
    private static async Task<bool> SameFile(Catch c, string part)
    {
        if (c.Sha == "") return true; // none listed, so the exact size is the check
        await using var file = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(file)).Equals(c.Sha, StringComparison.OrdinalIgnoreCase);
    }
}
