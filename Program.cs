using System.Diagnostics;
using ViudaNegra;

// "--scan" prints the result in the console window instead of opening the page.
if (args.Contains("--scan"))
{
    Console.WriteLine(HardwareScanner.Scan().ToReport());
    return;
}

int port = int.TryParse(Environment.GetEnvironmentVariable("VIUDA_PORT"), out int p) ? p : 7820;
string address = $"http://localhost:{port}";

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None); // start-up problems are explained in plain words below
builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port)); // this PC only, never the network
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache", // a new version shows at once
});
HardwareScan? lastScan = null;
app.MapGet("/api/hardware", () =>
{
    var scan = lastScan = HardwareScanner.Scan();
    return Results.Json(new { version = AppInfo.Version, scan, report = scan.ToReport() });
});
app.MapGet("/api/alive", (HttpContext http, IHostApplicationLifetime life) => Closer.Hold(http, life.ApplicationStopping));
app.MapGet("/api/types", () => Rules.Types().Select(t => new { t.Key, t.Label }));
app.MapGet("/api/search", async (string? type, string? q, string? sort, int? limit) => await Answer(async () =>
    await HuggingFace.Search(FindType(type), (q ?? "").Trim(),
        sort is "downloads" or "createdAt" ? sort : "trendingScore", Math.Clamp(limit ?? 24, 1, 96))));
app.MapGet("/api/model", async (string id, string? type, double? max) => !HuggingFace.GoodId(id)
    ? Results.BadRequest()
    : await Answer(async () => await ModelJudge.JudgeWithPartner(await HuggingFace.Details(id), FindType(type), lastScan ??= HardwareScanner.Scan(), ModelFolders.Known(), max ?? 0)));

// Anything that changes something needs this header, so another website can't press our buttons.
app.Use(async (http, next) =>
{
    if (HttpMethods.IsPost(http.Request.Method) && http.Request.Headers["X-Viuda"] != "1") { http.Response.StatusCode = 403; return; }
    await next();
});
app.MapGet("/api/folder", () => Folder(false));
app.MapPost("/api/folder/look", () => Folder(true));
app.MapPost("/api/folder", (FolderChoice choice) =>
{
    string path = choice.Path.Trim().Trim('"');
    if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return Results.Json(new { error = "That folder isn't there. Check the spelling." }, statusCode: 400);
    if (ModelFolders.Looks(path) < 2) return Results.Json(new { error = "That doesn't look like a models folder. It should have folders inside like checkpoints, loras and vae." }, statusCode: 400);
    Settings.Change(s => s.ModelsFolder = Path.GetFullPath(path));
    ModelFolders.ForgetShelf();
    return Folder(false);
});
app.MapPost("/api/token", (TokenChoice choice) =>
{
    Settings.Change(s => s.Token = choice.Token.Trim() is { Length: > 0 } t ? t : null);
    return Folder(false);
});
app.MapGet("/api/plan", async (string id, string path) => !HuggingFace.GoodId(id) ? Results.BadRequest() : await Answer(() => Catcher.Prepare(id, path)));
app.MapPost("/api/catch", async (CatchChoice c) => !HuggingFace.GoodId(c.Id) ? Results.BadRequest()
    : await Answer(async () => { await Catcher.Start(c.Id, c.Path, c.Place, Sidecar.Card(c.Card)); return new { ok = true }; }));
app.MapGet("/api/kit", async (string id, string path, string? type) => !HuggingFace.GoodId(id) ? Results.BadRequest()
    : await Answer(async () => await KitMaker.Make(id, path, FindType(type), lastScan ??= HardwareScanner.Scan())));
app.MapPost("/api/kit", async (CatchChoice[] set) => set.Length is 0 or > 20 || set.Any(c => !HuggingFace.GoodId(c.Id)) ? Results.BadRequest()
    : await Answer(async () => { await KitMaker.Start(set.Select(c => (c.Id, c.Path, c.Place, Sidecar.Card(c.Card))).ToList()); return new { ok = true }; }));
app.MapGet("/api/catches", () => Catcher.List());
app.MapPost("/api/catches/pause", (StopChoice c) => { Catcher.Pause(c.Key); return Results.Json(new { ok = true }); });
app.MapPost("/api/catches/resume", (StopChoice c) => { Catcher.Resume(c.Key); return Results.Json(new { ok = true }); });
app.MapPost("/api/details", async (CatchChoice[] set) => set.Length > 20 || set.Any(c => !HuggingFace.GoodId(c.Id)) ? Results.BadRequest()
    : await Answer(async () => new { done = await KitMaker.AddDetails(set.Select(c => (c.Id, c.Path, c.Place, Sidecar.Card(c.Card))).ToList()) }));
app.MapPost("/api/catches/stop", (StopChoice c) => { Catcher.Stop(c.Key); return Results.Json(new { ok = true }); });

static IResult Folder(bool lookAgain)
{
    var (path, found) = ModelFolders.Current(lookAgain);
    return Results.Json(new { path, found, free = path is null ? 0 : ModelFolders.FreeSpace(path), hasToken = Settings.Current.Token is { Length: > 0 } });
}

static ModelType? FindType(string? key) => Rules.Types().FirstOrDefault(t => t.Key == key);
static async Task<IResult> Answer<T>(Func<Task<T>> work)
{
    try { return Results.Json(await work()); }
    catch (HubException e) { return Results.Json(new { error = e.Message }, statusCode: 502); }
}

try
{
    await app.StartAsync();
}
catch (IOException)
{
    Console.WriteLine($"Port {port} is already in use. Viuda Negra may already be open at {address}");
    Environment.ExitCode = 1;
    return;
}

Console.WriteLine($"Viuda Negra {AppInfo.Version} is running at {address}");
Console.WriteLine("Close the page and this window closes too.");
if (!args.Contains("--no-browser"))
{
    try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
    catch { Console.WriteLine("Couldn't open your browser. Go to the address above."); }
}
_ = Closer.Watch(app.Lifetime);
await app.WaitForShutdownAsync();

record FolderChoice(string Path);
record TokenChoice(string Token);
record CatchChoice(string Id, string Path, string Place, string? Card = null);
record StopChoice(string Key);
