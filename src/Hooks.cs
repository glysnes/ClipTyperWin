using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClipTyper;

/// Globale hurtigtaster (RegisterHotKey). Tastetrykket «spises», så det ikke også når vinduet i forgrunnen.
sealed class HotKeys : NativeWindow, IDisposable
{
    readonly Dictionary<int, Action> handlers = new();
    int nextId = 1;

    public HotKeys() => CreateHandle(new CreateParams());

    /// Returnerer false hvis kombinasjonen allerede er tatt av et annet program
    public bool Register(Keys key, uint modifiers, Action action)
    {
        int id = nextId++;
        if (!Native.RegisterHotKey(Handle, id, modifiers | Native.MOD_NOREPEAT, (uint)key)) return false;
        handlers[id] = action;
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && handlers.TryGetValue((int)m.WParam, out var action)) action();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (var id in handlers.Keys) Native.UnregisterHotKey(Handle, id);
        handlers.Clear();
        DestroyHandle();
    }
}

/// Fanger brukerens Esc mens det skrives (lavnivå tastaturkrok). Våre egne syntetiske tastetrykk er
/// merket «injected» av Windows og ignoreres. Kroken må installeres på UI-tråden (den trenger en
/// meldingsløkke), og bare så lenge det skrives.
sealed class EscWatcher : IDisposable
{
    readonly Native.LowLevelKeyboardProc proc;   // holdes i live – ellers samles den inn mens Windows bruker den
    IntPtr hook;
    readonly Action onEsc;

    public EscWatcher(Action onEsc)
    {
        this.onEsc = onEsc;
        proc = Callback;
        hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
    }

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == Native.WM_KEYDOWN || wParam == Native.WM_SYSKEYDOWN))
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if (k.vkCode == 0x1B && (k.flags & Native.LLKHF_INJECTED) == 0) onEsc();
        }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }
}

/// Husker det siste vinduet i forgrunnen som ikke er oppgavelinjen eller ClipTyper selv.
/// Når man klikker i menyen ved klokka, tar menyen fokus – dette er vinduet det skal skrives til etterpå.
sealed class ForegroundTracker : IDisposable
{
    readonly Native.WinEventDelegate proc;   // holdes i live, som over
    IntPtr hook;
    static readonly uint ownPid = (uint)Environment.ProcessId;

    // Oppgavelinjen, systemstatusfeltet og overløpsmenyen der
    static readonly HashSet<string> shellClasses = new()
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow",
    };

    /// RDP-klienter: Remote Desktop-tilkobling (mstsc) og Windows App / Remote Desktop-appen (msrdc)
    static readonly HashSet<string> rdpProcesses = new(StringComparer.OrdinalIgnoreCase) { "mstsc", "msrdc" };

    public IntPtr Last { get; private set; }

    public ForegroundTracker()
    {
        proc = (_, _, hwnd, _, _, _, _) => Consider(hwnd);
        hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                                      IntPtr.Zero, proc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        Consider(Native.GetForegroundWindow());
    }

    void Consider(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == ownPid || shellClasses.Contains(Native.ClassName(hwnd))) return;
        Last = hwnd;
    }

    /// Gir fokus tilbake til vinduet man var i før menyen ble åpnet
    public void Restore()
    {
        if (Last != IntPtr.Zero && Native.IsWindow(Last)) Native.SetForegroundWindow(Last);
    }

    public bool LastIsRdp => IsRdp(Last);

    public static bool IsRdp(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        try { return rdpProcesses.Contains(Process.GetProcessById((int)pid).ProcessName); }
        catch { return false; }
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
        hook = IntPtr.Zero;
    }
}
