namespace ViudaNegra;

public record FolderRule(string Key, string Label, string[] Names);
public record FoundFolder(string Path, long Bytes, int Files);
public record Place(string Key, string Label, string Path);

/// <summary>Finds the models folder used by Mantis, ComfyUI, Forge or Stability Matrix, and knows its subfolders.</summary>
public static class ModelFolders
{
    private static readonly string[] Main = ["diffusion", "checkpoint", "encoder", "vae", "lora"];
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "$Recycle.Bin", "System Volume Information", "node_modules", ".git", "site-packages", "venv", ".venv", "proc", "sys", "WinSxS" };
    private static readonly EnumerationOptions Safe = new()
        { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
    private static readonly EnumerationOptions SafeDeep = new()
        { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System, RecurseSubdirectories = true };

    private static string Plain(string name) => name.Replace("-", "").Replace("_", "").Replace(" ", "").ToLowerInvariant();

    /// <summary>Which kind of folder a name means. "Stable-Diffusion" and "StableDiffusion" count as the same.</summary>
    public static string? KeyFor(string folderName) =>
        Rules.Folders().FirstOrDefault(r => r.Names.Any(n => Plain(n) == Plain(folderName)))?.Key;

    // ---- Finding ----

    /// <summary>Looks on the drive Viuda Negra is on. Only if nothing is there does it try the other drives.</summary>
    public static List<FoundFolder> Find()
    {
        List<string> roots;
        if (OperatingSystem.IsWindows())
        {
            string own = Path.GetPathRoot(AppContext.BaseDirectory)!;
            roots = [own, .. DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => d.RootDirectory.FullName).Where(r => !r.Equals(own, StringComparison.OrdinalIgnoreCase))];
        }
        else roots = [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)];

        var found = new List<FoundFolder>();
        var rules = Rules.Folders();
        for (int i = 0; i < roots.Count && (i == 0 || found.Count == 0); i++) Walk(roots[i], 0, rules, found);
        return found.OrderByDescending(f => f.Bytes).ToList();
    }

    private static void Walk(string folder, int depth, List<FolderRule> rules, List<FoundFolder> found)
    {
        string[] inside;
        try { inside = Directory.GetDirectories(folder, "*", Safe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }

        if (depth > 0 && Looks(folder) >= 2) { found.Add(Measure(folder)); return; }
        if (depth >= 7) return;
        foreach (string d in inside)
            if (!Skip.Contains(Path.GetFileName(d))) Walk(d, depth + 1, rules, found);
    }

    /// <summary>How many of the five main model subfolders are here. Two or more means it's a models folder.</summary>
    public static int Looks(string folder)
    {
        try
        {
            return Directory.GetDirectories(folder).Select(d => KeyFor(Path.GetFileName(d)))
                .Where(k => k is not null && Main.Contains(k)).Distinct().Count();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static bool IsModel(string file) => Path.GetExtension(file).ToLowerInvariant() is ".safetensors" or ".gguf" or ".ckpt" or ".sft";

    private static FoundFolder Measure(string folder)
    {
        long bytes = 0; int files = 0;
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", SafeDeep))
            if (IsModel(f.Name)) { bytes += f.Length; files++; }
        return new FoundFolder(folder, bytes, files);
    }

    // ---- The chosen folder ----

    private static List<FoundFolder>? lastFound;
    private static readonly object Gate = new(), Looking = new();

    /// <summary>The folder in use: the person's own choice, or the fullest one found.</summary>
    public static (string? Path, List<FoundFolder> Found) Current(bool lookAgain = false)
    {
        string? chosen = Known();
        if (chosen is not null && !lookAgain) return (chosen, lastFound ?? []); // known already, no need to search the drive
        lock (Looking) // one search at a time, and nothing else has to wait for it
            if (lastFound is null || lookAgain) lastFound = Find();
        string? path = Known() ?? lastFound.FirstOrDefault()?.Path;
        if (Known() is null && path is not null) Settings.Change(s => s.ModelsFolder = path);
        return (path, lastFound);
    }

    /// <summary>The folder if it's already known. Never waits for a search of the drive.</summary>
    public static string? Known() => Settings.Current.ModelsFolder is { } f && Directory.Exists(f) ? f : null;

    public static long FreeSpace(string folder)
    {
        // The drive whose name is the longest match, so a mounted folder on Linux counts as its own drive.
        string full = Path.GetFullPath(folder);
        return DriveInfo.GetDrives().Where(d => d.IsReady && full.StartsWith(d.RootDirectory.FullName, StringComparison.OrdinalIgnoreCase))
            .MaxBy(d => d.RootDirectory.FullName.Length)?.AvailableFreeSpace ?? 0;
    }

    /// <summary>Every kind of subfolder, using the ones already there and naming the missing ones the ComfyUI way.</summary>
    public static List<Place> Places(string models)
    {
        var here = Directory.GetDirectories(models);
        string? Existing(FolderRule r) => r.Names.Select(n => here.FirstOrDefault(d => Plain(Path.GetFileName(d)) == Plain(n))).FirstOrDefault(d => d is not null);
        var rules = Rules.Folders();
        string? checkpoints = rules.Where(r => r.Key == "checkpoint").Select(Existing).FirstOrDefault();
        return rules.Select(r =>
        {
            string? path = Existing(r);
            // Forge keeps every main model in Stable-diffusion.
            if (path is null && r.Key == "diffusion" && checkpoints is not null && Plain(Path.GetFileName(checkpoints)) == "stablediffusion") path = checkpoints;
            return new Place(r.Key, r.Label, path ?? Path.Combine(models, r.Names[0]));
        }).ToList();
    }

    // ---- What's already there ----

    private static (string Folder, DateTime When, Dictionary<string, List<(string Path, long Size)>> Files) shelf = ("", default, []);

    /// <summary>True when this file is already anywhere in the models folder.</summary>
    public static bool Have(string? models, string name, long size) => Copies(models, name, size).Count > 0;

    /// <summary>
    /// Every copy of this file, exact ones first. Programs such as Mantis and SwarmUI can save notes inside a model,
    /// which changes its size a little, so the same name at nearly the same size counts too.
    /// </summary>
    public static List<string> Copies(string? models, string name, long size)
    {
        if (models is null) return [];
        lock (Gate)
        {
            if (shelf.Folder != models || DateTime.UtcNow - shelf.When > TimeSpan.FromSeconds(30))
            {
                var files = new Dictionary<string, List<(string, long)>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    // Links are followed one level down, since Stability Matrix joins folders that way.
                    // A folder that's only another name for one already read is skipped, so nothing is counted twice.
                    var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string d in Directory.GetDirectories(models).OrderBy(d => new DirectoryInfo(d).LinkTarget is not null).Append(models))
                    {
                        if (!read.Add(RealPath(d))) continue;
                        foreach (var f in new DirectoryInfo(d).EnumerateFiles("*", d == models ? Safe : SafeDeep))
                            if (IsModel(f.Name))
                            {
                                if (!files.TryGetValue(f.Name, out var same)) files[f.Name] = same = [];
                                same.Add((f.FullName, f.Length));
                            }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                shelf = (models, DateTime.UtcNow, files);
            }
            long spare = Math.Min(8_000_000, size / 100);
            return shelf.Files.TryGetValue(name, out var all)
                ? all.Where(f => Math.Abs(f.Size - size) <= spare).OrderBy(f => f.Size != size).Select(f => f.Path).ToList() : [];
        }
    }

    public static string RealPath(string folder)
    {
        try { return Path.TrimEndingDirectorySeparator(new DirectoryInfo(folder).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(folder)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Path.GetFullPath(folder); }
    }

    /// <summary>A main model on this PC whose name contains the given one, such as "MiniMax-H3".</summary>
    public static string? HaveModelLike(string models, string name)
    {
        static string Squash(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        string wanted = Squash(name);
        if (wanted.Length < 4) return null;
        try
        {
            return Places(models).Where(p => p.Key is "diffusion" or "checkpoint" && Directory.Exists(p.Path)).Select(p => p.Path).Distinct()
                .SelectMany(p => new DirectoryInfo(p).EnumerateFiles("*", SafeDeep))
                .FirstOrDefault(f => IsModel(f.Name) && Squash(f.Name).Contains(wanted) && !Squash(f.Name).Contains("lora") && !Squash(f.Name).Contains("adapter"))?.Name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void ForgetShelf() { lock (Gate) shelf = ("", default, []); }
}
