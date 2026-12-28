using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ViudaNegra;

public static class AppInfo
{
    /// <summary>Comes from the Version line in ViudaNegra.csproj.</summary>
    public static readonly string Version = typeof(AppInfo).Assembly.GetName().Version!.ToString(3);
}

/// <summary>One graphics card. VramBytes is 0 when it could not be read.</summary>
public record GraphicsCard(string Name, string Maker, string Family, long VramBytes, string FoundBy);

public record HardwareScan(
    GraphicsCard? MainCard,
    List<GraphicsCard> OtherCards,
    long RamBytes,
    string Cpu,
    string System,
    List<string> Problems,
    string Board = "unknown")
{
    public static string Gb(long bytes) => bytes <= 0
        ? "unknown"
        : (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    public string ToReport()
    {
        var s = new StringBuilder($"VIUDA NEGRA {AppInfo.Version} hardware scan\n");
        void Card(string label, GraphicsCard c)
        {
            s.Append($"{label}: {c.Name}\n");
            s.Append($"  Maker: {c.Maker}\n  Family: {c.Family}\n  VRAM: {Gb(c.VramBytes)}\n  Found by: {c.FoundBy}\n");
        }
        if (MainCard is null) s.Append("Graphics card: none found\n");
        else Card("Graphics card", MainCard);
        foreach (var c in OtherCards) Card("Also found", c);
        s.Append($"System RAM: {Gb(RamBytes)}\nProcessor: {Cpu}\nMotherboard: {Board}\nSystem: {System}");
        foreach (var p in Problems) s.Append($"\nProblem: {p}");
        return s.ToString();
    }
}

/// <summary>Picks the right scanner for this PC. Only the two platform files differ per system.</summary>
public static class HardwareScanner
{
    public static HardwareScan Scan()
    {
        var problems = new List<string>();
        List<GraphicsCard> cards = [];
        long ram = 0;
        string cpu = "unknown", board = "unknown";

        T Try<T>(string what, Func<T> read, T fallback)
        {
            try { return read(); }
            catch (Exception e) { problems.Add($"{what}: {e.Message}"); return fallback; }
        }

        if (OperatingSystem.IsWindows())
        {
            cards = WindowsHardware.Cards(problems);
            ram = Try("Reading RAM", () => { return OperatingSystem.IsWindows() ? WindowsHardware.Ram() : 0; }, 0L);
            cpu = Try("Reading processor", () => { return OperatingSystem.IsWindows() ? WindowsHardware.Cpu() : ""; }, "unknown");
            board = Try("Reading motherboard", () => { return OperatingSystem.IsWindows() ? WindowsHardware.Board() : ""; }, "unknown");
        }
        else if (OperatingSystem.IsLinux())
        {
            cards = Try("Reading graphics cards", LinuxHardware.Cards, []);
            ram = Try("Reading RAM", LinuxHardware.Ram, 0L);
            cpu = Try("Reading processor", LinuxHardware.Cpu, "unknown");
            board = Try("Reading motherboard", LinuxHardware.Board, "unknown");
        }
        else problems.Add("This system isn't supported yet.");

        // The card with the most VRAM is the one models will run on.
        cards = cards.OrderByDescending(c => c.VramBytes).ToList();
        return new HardwareScan(cards.FirstOrDefault(), cards.Skip(1).ToList(), ram, cpu,
            SystemName(Environment.OSVersion.Version), problems, board);
    }

    /// <summary>Windows 11 still calls itself "10.0" inside; build 22000 and up is Windows 11.</summary>
    public static string SystemName(Version v) => !OperatingSystem.IsWindows()
        ? System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim()
        : WindowsName(v);

    public static string WindowsName(Version v) => v.Major == 10
        ? $"Windows {(v.Build >= 22000 ? 11 : 10)} (build {v.Build})"
        : $"Windows {v}";

    /// <summary>"Gigabyte Technology Co., Ltd." + "B550 AORUS PRO" reads as "Gigabyte B550 AORUS PRO". Filler text left by the maker counts as unknown.</summary>
    public static string BoardName(string? maker, string? model)
    {
        static string Real(string? s) => s is null || Regex.IsMatch(s, "to be filled|default string|not applicable|system manufacturer|system product|^(n/?a|none|unknown|x\\.x)$", RegexOptions.IgnoreCase) ? "" : s.Trim();
        string m = Real(maker), n = Real(model);
        if (n == "") return m == "" ? "unknown" : m;
        foreach (var (word, name) in new[] { ("gigabyte", "Gigabyte"), ("asus", "ASUS"), ("micro-star", "MSI"), ("asrock", "ASRock") })
            if (m.Contains(word, StringComparison.OrdinalIgnoreCase)) m = name;
        return m == "" || n.StartsWith(m, StringComparison.OrdinalIgnoreCase) ? n : $"{m} {n}";
    }

    public static string MakerFromId(uint vendorId) => vendorId switch
    {
        0x10DE => "Nvidia",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        _ => "Unknown",
    };
}

/// <summary>Reads rules/card-families.json, so new cards can be added without rebuilding.</summary>
public static class CardFamilies
{
    private record Rule(string Pattern, string Family);

    public static string Find(string cardName)
    {
        string file = Path.Combine(AppContext.BaseDirectory, "rules", "card-families.json");
        try
        {
            var rules = JsonSerializer.Deserialize<List<Rule>>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            string plain = cardName.Replace("(TM)", "").Replace("(R)", "");
            plain = Regex.Replace(plain, @"\s+", " ");
            return rules.FirstOrDefault(r => Regex.IsMatch(plain, r.Pattern, RegexOptions.IgnoreCase))?.Family
                ?? "Not in the list yet";
        }
        catch (Exception e) when (e is IOException or JsonException or ArgumentException)
        {
            return "Rules file couldn't be read";
        }
    }
}
