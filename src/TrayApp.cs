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
    readonly ClipboardHistory history = new();
    readonly Picker picker;
    EscWatcher? escWatcher;
    bool busy;

    const string TypeHotKeyText = "Ctrl+Alt+Shift+V";
    const string HistoryHotKeyText = "Ctrl+Shift+V";

    static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "?";

    public TrayApp()
    {
        ui.CreateControl();
        picker = new Picker(ui);
        history.Vault = settings.PersistHistory ? new HistoryVault() : null;
        history.Restore();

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

        var taken = new List<string>();
        if (!hotKeys.Register(Keys.V, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_SHIFT, () => Start(countdown: 0)))
            taken.Add(TypeHotKeyText);
        if (!hotKeys.Register(Keys.V, Native.MOD_CONTROL | Native.MOD_SHIFT, PickHistory))
            taken.Add(HistoryHotKeyText);
        if (taken.Count > 0)
        {
            icon.ShowBalloonTip(5000, "ClipTyper",
                $"{string.Join(" og ", taken)} er allerede i bruk av et annet program.", ToolTipIcon.Warning);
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
        Label($"Historikk\t{HistoryHotKeyText}");
        var remove = new ToolStripMenuItem("Fjern element") { Padding = new Padding(12, 0, 0, 0) };
        if (history.Items.Count == 0) remove.DropDownItems.Add(new ToolStripMenuItem("Historikken er tom") { Enabled = false });
        foreach (var clip in history.Items)
        {
            var title = clip.Concealed ? "••••••" : clip.Text.Trim().Replace("\r", "").Replace("\n", " ⏎ ");
            if (title.Length > 50) title = title[..50] + "…";
            var text = clip.Text;
            remove.DropDownItems.Add(Item(title.Replace("&", "&&"), () => history.Remove(text)));
        }
        menu.Items.Add(remove);
        Add("Tøm historikken", history.Clear, indent: true);
        Add("Husk etter omstart (kryptert)", TogglePersistHistory, check: settings.PersistHistory, indent: true);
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
        Label("Hold Alt ved slipp av Ctrl+Shift+V for å skrive som tastetrykk");
        Label("I Remote Desktop skrives det alltid – Alt limer inn");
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

    void TogglePersistHistory()
    {
        settings.PersistHistory ^= true;
        settings.Save();
        history.Vault = settings.PersistHistory ? new HistoryVault() : null;   // av: lagret historikk slettes
    }

    void ToggleAutostart()
    {
        try { Autostart.Enabled = !Autostart.Enabled; }
        catch (Exception e) { Alert("Kunne ikke endre oppstart ved innlogging", e.Message); }
    }

    void Quit()
    {
        icon.Visible = false;
        picker.Dispose();
        history.Dispose();   // lagrer historikken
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
        if (busy || picker.ActiveKind != null) return;
        string? clip = null;
        try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); }
        catch { /* utklippstavlen er låst av et annet program */ }
        if (string.IsNullOrEmpty(clip)) { SystemSounds.Beep.Play(); return; }
        TypeText(clip, countdown, secret: false, clearClipboard: settings.ClearAfter);
    }

    // MARK: Bla-og-slipp

    void PickHistory()
    {
        if (picker.ActiveKind is { } kind)
        {
            if (kind == Picker.Kind.History) picker.Advance();
            return;
        }
        if (busy) return;
        var items = history.Items.ToList();   // øyeblikksbilde: lista kan endres mens man blar
        picker.Begin(new Picker.Session
        {
            Kind = Picker.Kind.History,
            Title = "Historikk",
            Count = items.Count,
            TypeByDefault = ForegroundTracker.IsRdp(Native.GetForegroundWindow()),
            Target = settings.Target,
            Label = i => items[i].Concealed ? "••••••" : items[i].Text,
            Concealed = i => items[i].Concealed,
            Code = true,
            Commit = (i, c) =>
            {
                history.Promote(items[i]);
                Deliver(items[i].Text, secret: items[i].Concealed, c.TypeIt, codeMode: c.Code, target: c.Target);
            },
            Remove = i => history.Remove(items[i].Text),
        });
    }

    /// username: skrives/limes inn først, med Tab før teksten (innloggingsskjemaer)
    /// transient: holdes utenfor historikken, og utklippstavlen settes tilbake etterpå (funksjoner)
    void Deliver(string text, bool secret, bool typeIt, bool pressEnter = false, bool codeMode = false,
                 string? username = null, bool transient = false, Target? target = null)
    {
        if (typeIt)
            TypeText(text, countdown: 0, secret, clearClipboard: false, pressEnter, codeMode, username, target);
        else
            Paste(text, secret, pressEnter, username, transient);
    }

    /// Legger teksten på utklippstavlen og sender Ctrl+V. Hemmeligheter merkes, så de holdes utenfor
    /// Windows' utklippshistorikk og skysynkronisering, og forrige innhold settes tilbake etterpå.
    /// pressEnter: Enter sendes litt etter Ctrl+V, så mottakeren rekker å lime inn først.
    /// username: limes inn først, så Tab, så teksten.
    void Paste(string text, bool secret, bool pressEnter = false, string? username = null, bool transient = false)
    {
        var saved = secret || transient ? SnapshotClipboard() : null;
        // Brukernavnet er ikke hemmelig, men skal heller ikke havne i historikken
        uint ours = username != null ? Put(username, hide: true) : Put(text, hide: secret || transient);
        if (ours == 0) { SystemSounds.Beep.Play(); return; }

        var opts = new Typer.Options { DelayMs = settings.DelayMs };
        new Thread(() =>
        {
            Typer.WaitForModifierRelease(500);
            if (username != null)
            {
                Typer.CtrlV();
                Thread.Sleep(200);
                typer.PressTab(opts);
                Thread.Sleep(TabPauseMs);
                ours = (uint)ui.Invoke(() => Put(text, hide: secret || transient));
            }
            Typer.CtrlV();
            if (pressEnter)
            {
                Thread.Sleep(150);
                typer.PressEnter(opts);
            }
            if (saved == null) return;
            Thread.Sleep(1500);
            OnUi(() =>
            {
                if (Native.GetClipboardSequenceNumber() != ours) return;   // brukeren har kopiert noe nytt
                try { Clipboard.SetDataObject(saved, copy: true); } catch { }
            });
        }) { IsBackground = true }.Start();
    }

    /// Pause etter Tab mellom brukernavn og passord – innloggingsskjemaer (særlig over RDP) bruker litt tid
    /// på å flytte fokus, og uten pausen forsvinner første tegn i passordet
    const int TabPauseMs = 400;

    /// Skriver til utklippstavlen og returnerer sekvensnummeret (0 = feilet).
    /// hide: holdes utenfor ClipTypers egen historikk, Windows' utklippshistorikk og skysynkronisering.
    static uint Put(string s, bool hide)
    {
        var data = new DataObject();
        data.SetText(s, TextDataFormat.UnicodeText);
        if (hide)
        {
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));   // DWORD 0
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));      // DWORD 0
        }
        try
        {
            Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 50);
            return Native.GetClipboardSequenceNumber();
        }
        catch { return 0; }
    }

    /// Kopi av alt på utklippstavlen nå, så det kan settes tilbake etter at en hemmelighet er limt inn
    static DataObject? SnapshotClipboard()
    {
        try
        {
            var current = Clipboard.GetDataObject();
            if (current == null) return null;
            var copy = new DataObject();
            foreach (var format in current.GetFormats(autoConvert: false))
            {
                try { if (current.GetData(format, autoConvert: false) is { } d) copy.SetData(format, d); }
                catch { /* noen formater kan ikke leses ut – de hoppes over */ }
            }
            return copy;
        }
        catch { return null; }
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
    /// codeMode: nøytraliser auto-innrykk og autofullføring ved linjeskift (se Typer.CodeNewline).
    /// username: skrives først, med Tab mellom brukernavn og tekst.
    /// target: oppsett for denne skrivingen (E under bla-og-slipp); ellers valget i menyen.
    void TypeText(string raw, int countdown, bool secret, bool clearClipboard, bool pressEnter = false,
                  bool codeMode = false, string? username = null, Target? target = null)
    {
        if (busy) return;
        string text = TextUtil.Normalize(raw).Trim('\r', '\n');
        if (text.Length == 0) { SystemSounds.Beep.Play(); return; }
        string? user = username == null ? null : TextUtil.Normalize(username);

        var opts = new Typer.Options
        {
            Target = target ?? settings.Target,
            DelayMs = settings.DelayMs,
            AltGrAsCtrlAlt = settings.AltGrAsCtrlAlt,
            CodeMode = codeMode,
        };
        var map = KeyMap.Build(opts.Target);
        if (opts.Target != Target.Unicode)
        {
            var missing = ((user ?? "") + text)
                .Where(c => c is not (' ' or '\t' or '\r' or '\n') && !map.ContainsKey(c)).ToList();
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
                ok = true;
                if (user != null)
                {
                    // Brukernavnet skrives uten kodemodus; Tab flytter til passordfeltet
                    var plain = new Typer.Options
                    {
                        Target = opts.Target, DelayMs = opts.DelayMs, AltGrAsCtrlAlt = opts.AltGrAsCtrlAlt,
                    };
                    ok = typer.Type(user + "\t", map, plain);
                    for (int t = 0; t < TabPauseMs / 50 && ok && !typer.IsCancelled; t++) Thread.Sleep(50);
                    ok = ok && !typer.IsCancelled;
                }
                if (ok) ok = typer.Type(text, map, opts);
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
