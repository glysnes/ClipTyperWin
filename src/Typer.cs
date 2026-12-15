using System.Runtime.InteropServices;

namespace ClipTyper;

/// Sender tekst som syntetiske tastetrykk (SendInput). Kjøres på en bakgrunnstråd; Cancel() kan kalles
/// fra hvor som helst og stopper før neste tegn.
sealed class Typer
{
    volatile bool cancelled;

    public bool IsCancelled => cancelled;
    public void Cancel() => cancelled = true;
    public void Reset() => cancelled = false;

    public sealed class Options
    {
        public Target Target = Target.Norwegian;
        public int DelayMs = 12;
        public bool AltGrAsCtrlAlt;   // noen RDP-oppsett forstår ikke høyre Alt som AltGr
        public bool CodeMode;         // nøytraliser auto-innrykk og autofullføring ved hvert linjeskift
    }

    // Virtuelle tastkoder for modifikatorene, til å se om brukeren fortsatt holder dem nede
    static readonly int[] modifierVks = { 0x10, 0x11, 0x12, 0x5B, 0x5C };   // Shift, Ctrl, Alt, venstre/høyre Win

    /// Venter til brukeren har sluppet Ctrl/Alt/Shift/Win (etter en hurtigtast) – ellers blandes de inn i tegnene
    public static void WaitForModifierRelease(int timeoutMs = 3000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            if (modifierVks.All(vk => (Native.GetAsyncKeyState(vk) & 0x8000) == 0)) return;
            Thread.Sleep(20);
        }
    }

    /// Returnerer false hvis avbrutt
    public bool Type(string text, Dictionary<char, Stroke> map, Options o)
    {
        Native.timeBeginPeriod(1);
        try
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (cancelled) return false;
                char ch = text[i];
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') continue;   // \r\n = ett linjeskift
                    Newline(o);
                }
                else if (ch == '\n') Newline(o);
                else if (ch == '\t') Press(new Stroke(KeyMap.ScanTab, false), o);
                else if (ch == ' ') Press(new Stroke(KeyMap.ScanSpace, false), o);
                else if (o.Target == Target.Unicode)
                {
                    // Surrogatpar (emoji o.l.) sendes som to UTF-16-enheter etter hverandre
                    if (char.IsHighSurrogate(ch) && i + 1 < text.Length)
                    {
                        Unicode(ch, o.DelayMs, keyUpAfter: false);
                        Unicode(text[++i], o.DelayMs, keyUpAfter: false);
                        UnicodeUp(text[i - 1], o.DelayMs);
                        UnicodeUp(text[i], o.DelayMs);
                    }
                    else Unicode(ch, o.DelayMs, keyUpAfter: true);
                }
                else if (map.TryGetValue(ch, out var s))
                {
                    Press(s, o);
                    if (s.Dead) Press(new Stroke(KeyMap.ScanSpace, false), o);
                }
                // Tegn som mangler i kartet er sjekket før skrivingen starter (se TrayApp.TypeText)
            }
            return true;
        }
        finally
        {
            Native.timeEndPeriod(1);
        }
    }

    void Newline(Options o)
    {
        if (o.CodeMode) CodeNewline(o); else Press(new Stroke(KeyMap.ScanEnter, false), o);
    }

    /// Linjeskift i kode-editorer (SSMS, Visual Studio, PowerShell ISE o.l.):
    /// 1. Esc lukker en eventuell autofullføringsliste – ellers bruker den opp Enter (linjeskiftet forsvinner).
    /// 2. Etter Enter merkes auto-innrykket (Shift+Home), erstattes med ett mellomrom og slettes,
    ///    så markøren står i kolonne 0 og linjens eget innrykk kan skrives som det er.
    ///    Mellomrom + Backspace i stedet for bare Backspace, så linjeskiftet ikke slettes når det ikke var noe innrykk.
    void CodeNewline(Options o)
    {
        Press(new Stroke(KeyMap.ScanEsc, false), o);
        Thread.Sleep(20);
        Press(new Stroke(KeyMap.ScanEnter, false), o);
        Thread.Sleep(40);   // la editoren rykke inn før vi rydder
        Press(new Stroke(KeyMap.ScanHome, true, Shift: true), o);
        Press(new Stroke(KeyMap.ScanSpace, false), o);
        Press(new Stroke(KeyMap.ScanBackspace, false), o);
    }

    /// Enter alene (etter teksten eller etter innliming)
    public void PressEnter(Options o) => Press(new Stroke(KeyMap.ScanEnter, false), o);

    /// Tab alene (mellom brukernavn og passord)
    public void PressTab(Options o) => Press(new Stroke(KeyMap.ScanTab, false), o);

    /// Syntetisk Ctrl+V. Sendes som virtuelle taster (med skannekode), så programmet på denne maskinen
    /// tolker den med sitt eget oppsett.
    public static void CtrlV()
    {
        const ushort VK_CONTROL = 0x11, VK_V = 0x56;
        VirtualKey(VK_CONTROL, KeyMap.ScanLCtrl, down: true); Thread.Sleep(10);
        VirtualKey(VK_V, 0x2F, down: true); Thread.Sleep(10);
        VirtualKey(VK_V, 0x2F, down: false); Thread.Sleep(10);
        VirtualKey(VK_CONTROL, KeyMap.ScanLCtrl, down: false);
    }

    static void VirtualKey(ushort vk, ushort scan, bool down) =>
        Send(new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = down ? 0 : Native.KEYEVENTF_KEYUP });

    /// Ctrl+Alt+End – Remote Desktop gjør den om til Ctrl+Alt+Delete på maskinen på andre siden.
    /// (Ekte Ctrl+Alt+Delete kan ikke sendes syntetisk; Windows fanger den lokalt.)
    public void CtrlAltEnd()
    {
        const int d = 30;
        Key(KeyMap.ScanLCtrl, false, down: true); Thread.Sleep(d);
        Key(KeyMap.ScanLAlt, false, down: true); Thread.Sleep(d);
        Key(KeyMap.ScanEnd, true, down: true); Thread.Sleep(d);
        Key(KeyMap.ScanEnd, true, down: false); Thread.Sleep(d);
        Key(KeyMap.ScanLAlt, false, down: false); Thread.Sleep(d);
        Key(KeyMap.ScanLCtrl, false, down: false);
    }

    void Press(Stroke s, Options o)
    {
        int d = o.DelayMs;
        // Modifikatorene sendes som egne tastetrykk (skannekoder), i samme rekkefølge som en person ville
        var mods = new List<(ushort scan, bool ext)>();
        if (s.Shift) mods.Add((KeyMap.ScanLShift, false));
        if (s.AltGr)
        {
            if (o.AltGrAsCtrlAlt) { mods.Add((KeyMap.ScanLCtrl, false)); mods.Add((KeyMap.ScanLAlt, false)); }
            else mods.Add((KeyMap.ScanLAlt, true));   // høyre Alt = AltGr
        }
        foreach (var (scan, ext) in mods) { Key(scan, ext, down: true); Thread.Sleep(d); }
        Key(s.Scan, s.Extended, down: true); Thread.Sleep(d);
        Key(s.Scan, s.Extended, down: false); Thread.Sleep(d);
        for (int i = mods.Count - 1; i >= 0; i--) { Key(mods[i].scan, mods[i].ext, down: false); Thread.Sleep(d); }
    }

    static void Key(ushort scan, bool extended, bool down)
    {
        uint flags = Native.KEYEVENTF_SCANCODE;
        if (extended) flags |= Native.KEYEVENTF_EXTENDEDKEY;
        if (!down) flags |= Native.KEYEVENTF_KEYUP;
        Send(new Native.KEYBDINPUT { wScan = scan, dwFlags = flags });
    }

    static void Unicode(char ch, int delay, bool keyUpAfter)
    {
        Send(new Native.KEYBDINPUT { wScan = ch, dwFlags = Native.KEYEVENTF_UNICODE });
        Thread.Sleep(delay);
        if (keyUpAfter) UnicodeUp(ch, delay);
    }

    static void UnicodeUp(char ch, int delay)
    {
        Send(new Native.KEYBDINPUT { wScan = ch, dwFlags = Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP });
        Thread.Sleep(delay);
    }

    static readonly int inputSize = Marshal.SizeOf<Native.INPUT>();

    static void Send(Native.KEYBDINPUT ki)
    {
        var input = new[] { new Native.INPUT { type = Native.INPUT_KEYBOARD, U = new Native.InputUnion { ki = ki } } };
        Native.SendInput(1, input, inputSize);
    }
}
