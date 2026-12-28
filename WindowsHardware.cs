using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ViudaNegra;

/// <summary>
/// Windows detection. The common WMI "AdapterRAM" value is 32-bit and tops out at 4 GB,
/// so this asks DXGI (part of DirectX) instead, and falls back to the driver's 64-bit registry value.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe class WindowsHardware
{
    public static List<GraphicsCard> Cards(List<string> problems)
    {
        try
        {
            var cards = FromDxgi();
            if (cards.Count > 0) return cards;
            problems.Add("DirectX listed no graphics card, so the driver's registry entry was used.");
        }
        catch (Exception e) { problems.Add($"DirectX check failed ({e.Message}), so the driver's registry entry was used."); }

        try { return FromRegistry(); }
        catch (Exception e) { problems.Add($"Registry check failed: {e.Message}"); return []; }
    }

    // ---- DXGI ----

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid; // LUID is two 32-bit halves; read as one number here
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr factory);

    private static List<GraphicsCard> FromDxgi()
    {
        const int NotFound = unchecked((int)0x887A0002);
        const uint SoftwareAdapter = 2;
        var found = new List<GraphicsCard>();
        var seen = new HashSet<long>();
        var taken = new Dictionary<string, int>();
        List<string> plugged = PluggedInCards();

        Marshal.ThrowExceptionForHR(CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), out IntPtr factory));
        try
        {
            // Slot 12 of IDXGIFactory1 is EnumAdapters1; slot 10 of IDXGIAdapter1 is GetDesc1.
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)(*(void***)factory)[12];
            for (uint i = 0; ; i++)
            {
                IntPtr adapter;
                int hr = enumAdapters1(factory, i, &adapter);
                if (hr == NotFound) break;
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    AdapterDesc1 d;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, AdapterDesc1*, int>)(*(void***)adapter)[10];
                    Marshal.ThrowExceptionForHR(getDesc1(adapter, &d));
                    if ((d.Flags & SoftwareAdapter) != 0 || !seen.Add(d.Luid)) continue;

                    // DirectX can list one card twice (a virtual display borrows the real card's name).
                    // Never show more of a card than are really plugged in; two identical cards still show as two.
                    string id = $"PCI\\VEN_{d.VendorId:X4}&DEV_{d.DeviceId:X4}";
                    int real = plugged.Count(x => x.StartsWith(id, StringComparison.OrdinalIgnoreCase));
                    int used = taken.GetValueOrDefault(id);
                    if (real > 0 && used >= real) continue;
                    taken[id] = used + 1;

                    string name = new string(d.Description).Trim();
                    found.Add(new GraphicsCard(name, HardwareScanner.MakerFromId(d.VendorId),
                        CardFamilies.Find(name), (long)d.DedicatedVideoMemory, "DirectX"));
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return found;
    }

    // ---- Which cards are physically present, from Windows' device list ----

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(uint* length, char* filter, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(char* filter, char* buffer, uint length, uint flags);

    /// <summary>Device IDs of display cards present now. Empty if Windows won't say, which turns the duplicate check off.</summary>
    private static List<string> PluggedInCards()
    {
        const uint PresentOnly = 0x100, ByClass = 0x200;
        try
        {
            fixed (char* displayClass = "{4d36e968-e325-11ce-bfc1-08002be10318}")
            {
                uint length;
                if (CM_Get_Device_ID_List_SizeW(&length, displayClass, PresentOnly | ByClass) != 0 || length == 0) return [];
                var buffer = new char[length];
                fixed (char* b = buffer)
                    if (CM_Get_Device_ID_ListW(displayClass, b, length, PresentOnly | ByClass) != 0) return [];
                return [.. new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    // ---- Registry fallback ----

    private static List<GraphicsCard> FromRegistry()
    {
        var found = new List<GraphicsCard>();
        using var cls = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls is null) return found;
        foreach (string id in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
        {
            using var key = cls.OpenSubKey(id);
            if (key?.GetValue("DriverDesc") is not string name) continue;
            long vram = key.GetValue("HardwareInformation.qwMemorySize") switch
            {
                long l => l,
                byte[] { Length: >= 8 } b => BitConverter.ToInt64(b),
                _ => 0,
            };
            string pci = (key.GetValue("MatchingDeviceId") as string ?? "").ToUpperInvariant();
            uint vendor = pci.Contains("VEN_10DE") ? 0x10DEu : pci.Contains("VEN_1002") ? 0x1002u : pci.Contains("VEN_8086") ? 0x8086u : 0;
            if (vendor == 0) continue;
            found.Add(new GraphicsCard(name, HardwareScanner.MakerFromId(vendor), CardFamilies.Find(name), vram,
                "driver registry entry (may include a card that was removed)"));
        }
        return found;
    }

    // ---- RAM and processor ----

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    public static long Ram() => GetPhysicallyInstalledSystemMemory(out ulong kb)
        ? (long)kb * 1024
        : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; // slightly under the installed amount

    public static string Board()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return HardwareScanner.BoardName(key?.GetValue("BaseBoardManufacturer") as string, key?.GetValue("BaseBoardProduct") as string);
    }

    public static string Cpu()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "unknown";
    }
}
