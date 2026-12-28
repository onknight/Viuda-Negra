namespace ViudaNegra;

/// <summary>closes the app right after its last page is closed, but never in the middle of a catch.</summary>
public static class Closer
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2); // just long enough for a page refresh
    private static int open;
    private static DateTime? emptySince;

    /// <summary>Each open page holds this line for as long as it's open.</summary>
    public static async Task Hold(HttpContext http, CancellationToken closing)
    {
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-store";
        Interlocked.Increment(ref open);
        emptySince = null;
        try
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, closing);
            while (true)
            {
                await http.Response.WriteAsync(": here\n\n", over.Token);
                await http.Response.Body.FlushAsync(over.Token);
                await Task.Delay(TimeSpan.FromSeconds(3), over.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
        finally { if (Interlocked.Decrement(ref open) == 0) emptySince = DateTime.UtcNow; }
    }

    /// <summary>Does nothing until a page has been open at least once.</summary>
    public static async Task Watch(IHostApplicationLifetime app)
    {
        bool told = false;
        while (!app.ApplicationStopping.IsCancellationRequested)
        {
            await Task.Delay(200);
            if (Volatile.Read(ref open) > 0 || emptySince is not { } since || DateTime.UtcNow - since < Wait) { told = false; continue; }
            if (Catcher.List().Any(c => c.State is "waiting" or "catching" or "checking"))
            {
                if (!told) Console.WriteLine("Still catching. This window closes by itself when that's done.");
                told = true;
                continue;
            }
            Console.WriteLine("Page closed. Shutting down.");
            app.StopApplication();
            return;
        }
    }
}
