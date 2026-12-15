using System.Text;

namespace ClipTyper;

/// Ett tastetrykk som skannekode: den fysiske tasten pluss modifikatorer.
/// Over RDP er det skannekoden som sendes, og maskinen på andre siden tolker den med sitt eget oppsett.
readonly record struct Stroke(ushort Scan, bool Extended, bool Shift = false, bool AltGr = false, bool Dead = false);

/// Tastaturoppsettet på maskinen det skrives til
enum Target
{
    Norwegian,   // skannekoder for norsk oppsett
    Us,          // skannekoder for engelsk (US) oppsett
    Unicode,     // tegnene sendes som tekst (VK_PACKET) – uavhengig av oppsett
}

static class KeyMap
{
    // Faste skannekoder (sett 1)
    public const ushort ScanEsc = 0x01, ScanBackspace = 0x0E, ScanTab = 0x0F, ScanEnter = 0x1C,
        ScanLCtrl = 0x1D, ScanLShift = 0x2A, ScanLAlt = 0x38, ScanSpace = 0x39,
        ScanHome = 0x47, ScanEnd = 0x4F, ScanDelete = 0x53;   // Home/End/Delete er utvidede (E0)

    static string LayoutId(Target t) => t == Target.Us ? "00000409" : "00000414";

    static readonly Dictionary<Target, Dictionary<char, Stroke>> cache = new();

    /// Kartet fra tegn til tastetrykk for oppsettet, hentet fra Windows selv (VkKeyScanEx).
    /// Bare tegn som kan skrives med én tast (evt. med Shift/AltGr) er med; døde taster merkes,
    /// så de kan følges av mellomrom. Tom for Unicode-modus.
    public static Dictionary<char, Stroke> Build(Target target)
    {
        if (target == Target.Unicode) return new();
        if (cache.TryGetValue(target, out var cached)) return cached;

        // Oppsettet må lastes for å kunne slås opp. Var det ikke installert fra før, lastes det ut
        // igjen etterpå, så det ikke dukker opp i språkvelgeren (Win+Mellomrom).
        var before = LoadedLayouts();
        var hkl = Native.LoadKeyboardLayout(LayoutId(target), Native.KLF_NOTELLSHELL);
        var result = new Dictionary<char, Stroke>();
        try
        {
            if (hkl == IntPtr.Zero) return result;
            var candidates = Enumerable.Range(0x21, 0x7E - 0x21 + 1)
                .Concat(Enumerable.Range(0xA1, 0x24F - 0xA1 + 1))
                .Append(0x20AC)   // €
                .Select(i => (char)i);
            foreach (var ch in candidates)
            {
                short r = Native.VkKeyScanEx(ch, hkl);
                if (r == -1) continue;
                uint vk = (uint)(r & 0xFF);
                int state = (r >> 8) & 0xFF;
                bool shift = (state & 1) != 0, ctrl = (state & 2) != 0, alt = (state & 4) != 0;
                if (ctrl != alt) continue;   // bare Ctrl eller bare Alt gir kontrolltegn, ikke tekst
                uint sc = Native.MapVirtualKeyEx(vk, Native.MAPVK_VK_TO_VSC_EX, hkl);
                if (sc == 0) continue;
                result[ch] = new Stroke((ushort)(sc & 0xFF), (sc & 0xFF00) == 0xE000, shift, ctrl && alt,
                                        IsDead(vk, sc, shift, ctrl && alt, hkl));
            }
        }
        finally
        {
            if (hkl != IntPtr.Zero && !before.Contains(hkl)) Native.UnloadKeyboardLayout(hkl);
        }
        cache[target] = result;
        return result;
    }

    static HashSet<IntPtr> LoadedLayouts()
    {
        int n = Native.GetKeyboardLayoutList(0, null);
        var list = new IntPtr[Math.Max(n, 0)];
        if (n > 0) Native.GetKeyboardLayoutList(n, list);
        return list.ToHashSet();
    }

    /// En død tast gir ingen tegn alene (ToUnicodeEx returnerer -1), men venter på neste tast
    static bool IsDead(uint vk, uint scan, bool shift, bool altGr, IntPtr hkl)
    {
        var keys = new byte[256];
        if (shift) keys[0x10] = 0x80;                          // VK_SHIFT
        if (altGr) { keys[0x11] = 0x80; keys[0x12] = 0x80; }   // VK_CONTROL + VK_MENU
        var buf = new StringBuilder(8);
        return Native.ToUnicodeEx(vk, scan, keys, buf, buf.Capacity, 0x4, hkl) < 0;
    }
}
