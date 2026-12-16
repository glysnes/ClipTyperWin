using System.Runtime.InteropServices;

namespace ClipTyper;

// MARK: - Bla-og-slipp
// Mens Ctrl+Shift holdes blar hvert trykk på V til neste element. Slipp = lim inn (eller tastetrykk i
// RDP-klienter). Hvert nytt trykk på Alt bytter mellom å lime inn og skrive – valget huskes, så det spiller
// ingen rolle om Alt slippes før Ctrl+Shift.
// I historikken slår K kodemodus av/på (gjelder bare når det skrives som tastetrykk): auto-innrykk og
// autofullføring i kode-editorer nøytraliseres ved hvert linjeskift.
// E bytter mellom norsk og engelsk (US) oppsett for denne økten (bare når det skrives med skannekoder).
// Del fjerner elementet, Esc eller Q avbryter (Ctrl+Shift+Esc når ikke frem til Windows i noen VM-er, f.eks. UTM).
// Passord (Ctrl+Shift+B) og funksjoner (Ctrl+Shift+X) kommer i del 3; Session har allerede plass til dem
// (Enter, brukernavn, lagre som passord/funksjon), som i Mac-utgaven.
//
// Tastene under økten fanges med en lavnivå tastaturkrok som «spiser» dem, så de ikke også når programmet
// i forgrunnen (Ctrl+Shift+Esc ville ellers åpnet Oppgavebehandling). Kroken installeres når økten starter,
// så den ligger foran Remote Desktop sin egen krok.

sealed class Picker : IDisposable
{
    public enum Kind { History, Passwords, Functions }

    public readonly record struct Choice(bool TypeIt, bool Enter, bool Code, bool User, Target Target);

    public sealed class Session
    {
        public required Kind Kind { get; init; }
        public required string Title { get; init; }
        public required int Count { get; init; }
        public required bool TypeByDefault { get; init; }              // skriv som tastetrykk uten Alt (RDP-klient i forgrunnen)
        public required Target Target { get; init; }                   // valgt oppsett i menyen
        public required Func<int, string> Label { get; init; }         // det som vises i overlayet
        public required Action<int, Choice> Commit { get; init; }
        public Func<int, bool>? Enter { get; init; }                   // Enter etterpå som standard (null = ikke aktuelt)
        public bool Code { get; init; }                                // K: kodemodus er aktuelt
        public Func<int, bool>? HasUser { get; init; }                 // U: elementet har brukernavn (null = ikke aktuelt)
        public Action<int>? Save { get; init; }                        // P: lagre i passordlista
        public Action<int>? SaveFunction { get; init; }                // F: lagre som funksjon
        public Action<int>? Remove { get; init; }                      // Del: fjern fra lista
        public Func<int, bool>? Concealed { get; init; }               // skjult element (vises ikke, heller ikke lengden)
    }

    Session? session;
    List<int> order = new();     // gjenværende indekser i økten (Del fjerner herfra)
    int index;
    bool optionFlipped;          // hvert nytt trykk på Alt bytter mellom å skrive og lime inn
    bool? enterOverride;         // satt med Enter – gjelder resten av økten
    bool codeMode, userMode, layoutSwapped;
    readonly Overlay overlay = new();
    readonly System.Windows.Forms.Timer poll = new() { Interval = 30 };
    readonly Native.LowLevelKeyboardProc hookProc;   // holdes i live mens Windows bruker den
    IntPtr hook;
    readonly HashSet<uint> down = new();             // taster som er nede (for å se bort fra autorepetisjon)
    readonly Control ui;

    const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;

    public Picker(Control ui)
    {
        this.ui = ui;
        hookProc = HookCallback;
        poll.Tick += (_, _) => CheckModifiers();
    }

    public Kind? ActiveKind => session?.Kind;

    bool TypeIt => (session?.TypeByDefault ?? false) != optionFlipped;
    bool CanSwapLayout => session is { Target: not Target.Unicode };
    Target EffectiveTarget
    {
        get
        {
            if (session is not { } s) return Target.Norwegian;
            if (!layoutSwapped || !CanSwapLayout) return s.Target;
            return s.Target == Target.Us ? Target.Norwegian : Target.Us;
        }
    }
    bool HasUser(int i) => session?.HasUser?.Invoke(i) ?? false;
    bool UserFor(int i) => userMode && HasUser(i);
    bool EnterFor(int i) => enterOverride ?? session?.Enter?.Invoke(i) ?? false;

    public void Begin(Session s)
    {
        if (session != null) return;
        if (s.Count == 0) { System.Media.SystemSounds.Beep.Play(); return; }
        session = s;
        order = Enumerable.Range(0, s.Count).ToList();
        index = 0;
        enterOverride = null;
        codeMode = userMode = layoutSwapped = false;
        optionFlipped = Pressed(VK_MENU);   // holdt nede ved start = ett trykk
        down.Clear();
        // En Alt som allerede er nede regnes som sett, så autorepetisjonen ikke bytter tilbake
        foreach (uint vk in new uint[] { 0xA4, 0xA5 }) if (Pressed((int)vk)) down.Add(vk);
        hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, hookProc, Native.GetModuleHandle(null), 0);
        poll.Start();
        Show(roll: false);
    }

    public void Advance()
    {
        if (session == null) return;
        index = (index + 1) % order.Count;
        Show(roll: true);
    }

    static bool Pressed(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    // MARK: Taster under økten

    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || session == null) return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
        // Våre egne syntetiske tastetrykk og Ctrl/Shift (som avgjør når økten slutter) slipper gjennom
        if ((k.flags & Native.LLKHF_INJECTED) != 0 || k.vkCode is 0x10 or 0x11 or 0xA0 or 0xA1 or 0xA2 or 0xA3)
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);

        bool isDown = wParam == Native.WM_KEYDOWN || wParam == Native.WM_SYSKEYDOWN;
        if (!isDown) { down.Remove(k.vkCode); return 1; }
        if (!down.Add(k.vkCode)) return 1;   // autorepetisjon
        uint vk = k.vkCode;
        ui.BeginInvoke(() => KeyPressed(vk));
        return 1;   // alt annet spises mens økten varer
    }

    void KeyPressed(uint vk)
    {
        if (session is not { } s) return;
        switch (vk)
        {
            case 0x12 or 0xA4 or 0xA5:   // Alt
                optionFlipped = !optionFlipped; Show(roll: false);
                break;
            case 0x1B or 0x51: End(); break;                                 // Esc eller Q (Esc når ikke frem i noen VM-er)
            case 0x2E or 0x08: if (s.Remove != null) RemovePressed(); break;  // Delete / Backspace
            case 0x0D: if (s.Enter != null) { enterOverride = !EnterFor(order[index]); Show(false); } break;
            case 0x4B: if (s.Code) { codeMode = !codeMode; Show(false); } break;                // K
            case 0x45: if (CanSwapLayout) { layoutSwapped = !layoutSwapped; Show(false); } break; // E
            case 0x55:                                                                          // U
                if (s.HasUser == null) break;
                if (!HasUser(order[index])) { System.Media.SystemSounds.Beep.Play(); break; }
                userMode = !userMode;
                Show(false);
                break;
            case 0x50: if (s.Save != null && End() is (var ps, var pi)) ps.Save?.Invoke(pi); break;              // P
            case 0x46: if (s.SaveFunction != null && End() is (var fs, var fi)) fs.SaveFunction?.Invoke(fi); break; // F
            default:
                if (vk == NextKey(s.Kind)) Advance();
                break;
        }
    }

    static uint NextKey(Kind k) => k switch { Kind.History => 0x56, Kind.Passwords => 0x42, _ => 0x58 };   // V, B, X

    void RemovePressed()
    {
        if (session is not { } s) return;
        int i = order[index];
        order.RemoveAt(index);
        s.Remove?.Invoke(i);
        if (order.Count == 0) { End(); return; }
        index = Math.Min(index, order.Count - 1);
        Show(roll: true);
    }

    void CheckModifiers()
    {
        if (session == null) return;
        if (Pressed(VK_CONTROL) && Pressed(VK_SHIFT)) return;
        var c = new Choice(TypeIt, EnterFor(order[index]), codeMode && TypeIt, UserFor(order[index]), EffectiveTarget);
        if (End() is (var s, var i)) s.Commit(i, c);
    }

    (Session, int)? End()
    {
        if (session is not { } s) return null;
        poll.Stop();
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
        overlay.Hide();
        session = null;
        return (s, order[index]);
    }

    // MARK: Overlayet

    void Show(bool roll)
    {
        if (session is not { } s) return;
        bool pasteNow = s.TypeByDefault == optionFlipped;
        int i = order[index];
        bool codeActive = s.Code && codeMode && !pasteNow;
        bool swapActive = layoutSwapped && CanSwapLayout && !pasteNow;
        bool concealed = s.Concealed?.Invoke(i) ?? false;

        var c = new OverlayContent
        {
            Title = s.Title,
            Glyph = (char)(s.Kind switch { Kind.History => 0xE81C, Kind.Passwords => 0xE8D7, _ => 0xE756 }),
            Tint = s.Kind switch
            {
                Kind.History => Color.FromArgb(255, 204, 0),     // gul
                Kind.Passwords => Color.FromArgb(255, 69, 58),   // rød
                _ => Color.FromArgb(10, 132, 255),               // blå
            },
            Position = index,
            Total = order.Count,
            Body = s.Label(i),
            Highlight = s.Kind != Kind.History,
            Concealed = concealed,
            Action = pasteNow ? "Lim inn" : "Skriv som tastetrykk",
            ActionGlyph = (char)(pasteNow ? 0xE77F : 0xE765),
        };

        // Faste plasser hele økten: et valg som er av vises dempet i stedet for å forsvinne,
        // så merkelappene ikke flytter seg når man bytter mellom å skrive og lime inn
        string[] none = [];
        if (s.HasUser != null) c.Flags.Add(((char)0xE77B, "Brukernavn", none, UserFor(i)));
        if (s.Enter != null) c.Flags.Add(((char)0xE751, "Enter", none, EnterFor(i)));
        if (s.Code) c.Flags.Add(((char)0xE943, "Kode", none, codeActive));
        if (CanSwapLayout) c.Flags.Add(((char)0xE774, EffectiveTarget == Target.Us ? "EN" : "NO", ["EN", "NO"], swapActive));

        // Samme taster hele økten (det som ikke gjelder nå vises dempet), og hver forklaring er like bred
        // som sin lengste variant, så tastene står på samme plass uansett hva de viser
        c.Hints.Add((((char)NextKey(s.Kind)).ToString(), "neste", none, true));
        c.Hints.Add(("Alt", pasteNow ? "skriv i stedet" : "lim inn i stedet", ["skriv i stedet", "lim inn i stedet"], true));
        if (s.Enter != null) c.Hints.Add(("Enter", EnterFor(i) ? "uten Enter" : "med Enter", ["uten Enter", "med Enter"], true));
        if (s.HasUser != null)
            c.Hints.Add(("U", userMode ? "bare passord" : "med brukernavn", ["bare passord", "med brukernavn"], HasUser(i)));
        if (s.Code) c.Hints.Add(("K", codeMode ? "uten kodemodus" : "kodemodus", ["uten kodemodus", "kodemodus"], !pasteNow));
        if (CanSwapLayout) c.Hints.Add(("E", EffectiveTarget == Target.Us ? "norsk" : "engelsk", ["norsk", "engelsk"], !pasteNow));
        if (s.Save != null) c.Hints.Add(("P", "lagre som passord", none, true));
        if (s.SaveFunction != null) c.Hints.Add(("F", "lagre som funksjon", none, !concealed));
        if (s.Remove != null) c.Hints.Add(("Del", "fjern", none, true));
        c.Hints.Add(("Esc/Q", "avbryt", none, true));

        // Rullehjulet: opptil to naboer over og under. Over vises bare elementer som faktisk ligger før
        // (ingen omløp), så det er tomt over det første – da ser man at man står på det første. Under går
        // lista rundt, så man ser hva som kommer etter det siste. Hvert element vises bare én gang.
        int rest = order.Count - 1;
        int above = Math.Min(Math.Min(2, index), rest / 2);
        int below = Math.Min(2, rest - above);
        for (int k = -above; k <= below; k++)
        {
            int j = order[((index + k) % order.Count + order.Count) % order.Count];
            bool hidden = s.Concealed?.Invoke(j) ?? false;
            c.Wheel.Add(new WheelItem(j, k, hidden ? "•••••• (skjult)" : s.Label(j)));
        }

        overlay.Show(c, animated: roll);
    }

    public void Dispose()
    {
        End();
        overlay.Dispose();
        poll.Dispose();
    }
}
