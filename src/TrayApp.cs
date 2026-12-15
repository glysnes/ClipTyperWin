using System.Media;
using System.Reflection;

namespace ClipTyper;

/// Appen er bare et ikon ved klokka med en meny – ingen vinduer. Eier innstillinger, hurtigtaster og skrivingen.
sealed class TrayApp : ApplicationContext
{
    readonly Settings settings = Settings.Load();
    readonly Typer typer = new();
    readonly HotKeys hotKeys = new();
    readonly ForegroundTracker tracker = new();
    readonly NotifyIcon icon = new();
    readonly ContextMenuStrip menu = new();
    readonly Control ui = new();   // for å komme tilbake til UI-tråden fra skrivetråden
    EscWatcher? escWatcher;
    bool busy;

    const string TypeHotKeyText = "Ctrl+Alt+Shift+V";

    static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "?";

    public TrayApp()
    {
        ui.CreateControl();

        icon.Icon = TrayIcons.Idle();
        icon.Text = "ClipTyper";
        icon.ContextMenuStrip = menu;
        icon.Visible = true;
        // Venstreklikk åpner også menyen (NotifyIcon gjør det bare ved høyreklikk)
        icon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.Invoke(icon, null);
        };
        menu.Opening += (_, _) => BuildMenu();
        BuildMenu();

        if (!hotKeys.Register(Keys.V, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_SHIFT, () => Start(countdown: 0)))
        {
            icon.ShowBalloonTip(5000, "ClipTyper",
                $"{TypeHotKeyText} er allerede i bruk av et annet program. Skriving fra menyen virker fortsatt.",
                ToolTipIcon.Warning);
        }

        if (!settings.AutostartInitialized)   // slås på ved første oppstart, som på Mac
        {
            settings.AutostartInitialized = true;
            settings.Save();
            try { Autostart.Enabled = true; } catch { /* ikke kritisk */ }
        }
    }

    // MARK: Meny

    void BuildMenu()
    {
        menu.Items.Clear();

        Add($"Skriv utklippstavlen\t{TypeHotKeyText}", () =>
        {
            tracker.Restore();   // menyen tok fokus – tilbake til vinduet man var i
            Start(settings.CountdownSeconds);
        });
        Add("Send Ctrl+Alt+Delete til Remote Desktop", SendCtrlAltDelete, enabled: tracker.LastIsRdp);
        menu.Items.Add(new ToolStripSeparator());

        Label("Oppsett på målmaskinen:");
        Add("Norsk  (skannekoder)", () => SetTarget(Target.Norwegian), check: settings.Target == Target.Norwegian, indent: true);
        Add("Engelsk US  (skannekoder)", () => SetTarget(Target.Us), check: settings.Target == Target.Us, indent: true);
        Add("Unicode  (tegnene som tekst)", () => SetTarget(Target.Unicode), check: settings.Target == Target.Unicode, indent: true);
        menu.Items.Add(new ToolStripSeparator());

        var delay = new ToolStripMenuItem("Pause mellom taster");
        foreach (var ms in new[] { 5, 12, 25, 50 })
            delay.DropDownItems.Add(Item($"{ms} ms", () => { settings.DelayMs = ms; settings.Save(); }, check: settings.DelayMs == ms));
        menu.Items.Add(delay);

        var countdown = new ToolStripMenuItem("Nedtelling (fra meny)");
        foreach (var s in new[] { 1, 2, 3, 5 })
            countdown.DropDownItems.Add(Item($"{s} sek", () => { settings.CountdownSeconds = s; settings.Save(); },
                                             check: settings.CountdownSeconds == s));
        menu.Items.Add(countdown);

        var advanced = new ToolStripMenuItem("Avansert");
        advanced.DropDownItems.Add(Item("AltGr som Ctrl+Alt", () => { settings.AltGrAsCtrlAlt ^= true; settings.Save(); },
                                        check: settings.AltGrAsCtrlAlt, enabled: settings.Target == Target.Norwegian));
        menu.Items.Add(advanced);

        Add("Tøm utklippstavlen etterpå", () => { settings.ClearAfter ^= true; settings.Save(); }, check: settings.ClearAfter);
        menu.Items.Add(new ToolStripSeparator());

        bool autostart = false;
        try { autostart = Autostart.Enabled; } catch { }
        Add("Start ved innlogging", ToggleAutostart, check: autostart);
        Label($"Versjon {Version}");
        menu.Items.Add(new ToolStripSeparator());
        Label("Esc avbryter skriving");
        Add("Avslutt", Quit);
    }

    ToolStripMenuItem Item(string text, Action action, bool check = false, bool enabled = true)
    {
        var it = new ToolStripMenuItem(text) { Checked = check, Enabled = enabled };
        it.Click += (_, _) => action();
        return it;
    }

    void Add(string text, Action action, bool check = false, bool enabled = true, bool indent = false)
    {
        var it = Item(text, action, check, enabled);
        if (indent) it.Padding = new Padding(12, 0, 0, 0);
        menu.Items.Add(it);
    }

    void Label(string text) => menu.Items.Add(new ToolStripMenuItem(text) { Enabled = false });

    void SetTarget(Target t)
    {
        settings.Target = t;
        settings.Save();
    }

    void ToggleAutostart()
    {
        try { Autostart.Enabled = !Autostart.Enabled; }
        catch (Exception e) { Alert("Kunne ikke endre oppstart ved innlogging", e.Message); }
    }

    void Quit()
    {
        icon.Visible = false;
        hotKeys.Dispose();
        tracker.Dispose();
        escWatcher?.Dispose();
        ExitThread();
    }

    static void Alert(string title, string text) =>
        MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);

    void OnUi(Action a) => ui.BeginInvoke(a);

    // MARK: Skriving

    void Start(int countdown)
    {
        if (busy) return;
        string? clip = null;
        try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); }
        catch { /* utklippstavlen er låst av et annet program */ }
        if (string.IsNullOrEmpty(clip)) { SystemSounds.Beep.Play(); return; }
        TypeText(clip, countdown, secret: false, clearClipboard: settings.ClearAfter);
    }

    /// Ctrl+Alt+End til RDP-klienten, som sender Ctrl+Alt+Delete videre
    void SendCtrlAltDelete()
    {
        if (busy) return;
        if (!tracker.LastIsRdp) { SystemSounds.Beep.Play(); return; }
        busy = true;
        tracker.Restore();
        new Thread(() =>
        {
            Thread.Sleep(200);   // la menyen lukke seg og RDP-vinduet få fokus
            Typer.WaitForModifierRelease();
            typer.CtrlAltEnd();
            OnUi(() => busy = false);
        }) { IsBackground = true }.Start();
    }

    /// secret: feilmeldinger skal ikke avsløre innholdet.
    /// pressEnter: Enter til slutt – bare hvis hele teksten ble skrevet (ikke avbrutt med Esc).
    void TypeText(string raw, int countdown, bool secret, bool clearClipboard, bool pressEnter = false)
    {
        if (busy) return;
        string text = TextUtil.Normalize(raw).Trim('\r', '\n');
        if (text.Length == 0) { SystemSounds.Beep.Play(); return; }

        var opts = new Typer.Options
        {
            Target = settings.Target,
            DelayMs = settings.DelayMs,
            AltGrAsCtrlAlt = settings.AltGrAsCtrlAlt,
        };
        var map = KeyMap.Build(opts.Target);
        if (opts.Target != Target.Unicode)
        {
            var missing = text.Where(c => c is not (' ' or '\t' or '\r' or '\n') && !map.ContainsKey(c)).ToList();
            if (missing.Count > 0)
            {
                Alert("Kan ikke skrive alle tegnene", secret
                    ? "Teksten inneholder tegn som ikke finnes på valgt tastaturoppsett."
                    : $"Disse tegnene finnes ikke på valgt tastaturoppsett: {TextUtil.Describe(missing)}\n\n" +
                      "Velg «Unicode» i menyen for å sende dem som tekst.");
                return;
            }
        }

        busy = true;
        typer.Reset();
        escWatcher = new EscWatcher(typer.Cancel);

        new Thread(() =>
        {
            for (int i = countdown; i >= 1 && !typer.IsCancelled; i--)
            {
                int n = i;
                OnUi(() => SetIcon(TrayIcons.Countdown(n)));
                for (int t = 0; t < 10 && !typer.IsCancelled; t++) Thread.Sleep(100);
            }
            Typer.WaitForModifierRelease();
            Thread.Sleep(150);

            bool ok = false;
            if (!typer.IsCancelled)
            {
                OnUi(() => SetIcon(TrayIcons.Typing()));
                ok = typer.Type(text, map, opts);
                if (ok && pressEnter)
                {
                    Thread.Sleep(100);
                    if (!typer.IsCancelled) typer.PressEnter(opts); else ok = false;
                }
            }

            OnUi(() =>
            {
                if (ok && clearClipboard) { try { Clipboard.Clear(); } catch { } }
                if (!ok) SystemSounds.Beep.Play();
                escWatcher?.Dispose();
                escWatcher = null;
                SetIcon(TrayIcons.Idle());
                busy = false;
            });
        }) { IsBackground = true }.Start();
    }

    void SetIcon(Icon i)
    {
        var old = icon.Icon;
        icon.Icon = i;
        old?.Dispose();
    }
}
