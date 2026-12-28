using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ViudaNegra;

/// <summary>Linux detection: nvidia-smi for Nvidia, the kernel's own files for AMD and Intel.</summary>
public static class LinuxHardware
{
    public static List<GraphicsCard> Cards()
    {
        var found = new List<GraphicsCard>();
        foreach (string line in Run("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits").Split('\n'))
        {
            int comma = line.LastIndexOf(',');
            if (comma < 0 || !long.TryParse(line[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long mib)) continue;
            string name = line[..comma].Trim();
            found.Add(new GraphicsCard(name, "Nvidia", CardFamilies.Find(name), mib * 1048576, "nvidia-smi"));
        }

        if (!Directory.Exists("/sys/class/drm")) return found;
        foreach (string dir in Directory.GetDirectories("/sys/class/drm").Where(d => Regex.IsMatch(d, @"/card\d+$")))
        {
            string vendorText = Read($"{dir}/device/vendor");
            if (!vendorText.StartsWith("0x")) continue;
            string maker = HardwareScanner.MakerFromId(Convert.ToUInt32(vendorText, 16));
            if (maker == "Unknown" || (maker == "Nvidia" && found.Any(c => c.Maker == "Nvidia"))) continue;
            _ = long.TryParse(Read($"{dir}/device/mem_info_vram_total"), out long vram); // AMD only
            string slot = Regex.Match(Read($"{dir}/device/uevent"), @"PCI_SLOT_NAME=(\S+)").Groups[1].Value;
            var fields = Regex.Matches(slot == "" ? "" : Run("lspci", $"-mm -s {slot}"), "\"([^\"]*)\"");
            string name = fields.Count > 2 ? fields[2].Groups[1].Value : $"{maker} graphics";
            found.Add(new GraphicsCard(name, maker, CardFamilies.Find(name), vram, "Linux kernel"));
        }
        return found;
    }

    public static long Ram() =>
        long.Parse(Regex.Match(File.ReadAllText("/proc/meminfo"), @"MemTotal:\s+(\d+)").Groups[1].Value) * 1024;

    public static string Board() =>
        HardwareScanner.BoardName(Read("/sys/class/dmi/id/board_vendor"), Read("/sys/class/dmi/id/board_name"));

    public static string Cpu()
    {
        var m = Regex.Match(File.ReadAllText("/proc/cpuinfo"), @"model name\s*:\s*(.+)");
        return m.Success ? m.Groups[1].Value.Trim() : "unknown";
    }

    private static string Read(string path)
    {
        try { return File.ReadAllText(path).Trim(); } catch { return ""; }
    }

    private static string Run(string program, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? text : "";
        }
        catch { return ""; } // not installed
    }
}
