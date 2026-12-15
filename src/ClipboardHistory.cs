using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ClipTyper;

/// Ett element i historikken. Concealed: kopiert fra et program som ber om at innholdet ikke havner i
/// Windows' utklippshistorikk (typisk passordbehandlere). Det vises som •••••• og lagres aldri på disk.
sealed record Clip(string Text, bool Concealed);

/// De siste 20 tekstene som er kopiert. Windows varsler om endringer (AddClipboardFormatListener),
/// så det trengs ingen polling.
sealed class ClipboardHistory : NativeWindow, IDisposable
{
    public const int MaxItems = 20;
    readonly List<Clip> items = new();
    public IReadOnlyList<Clip> Items => items;

    HistoryVault? vault;
    readonly System.Windows.Forms.Timer saveTimer = new() { Interval = 3000 };
    readonly System.Windows.Forms.Timer retryTimer = new() { Interval = 60 };
    int retries;

    // Formater som andre programmer bruker for å be om at innholdet holdes utenfor historikk og overvåking
    // (https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats)
    public static readonly uint ExcludeFormat = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    public static readonly uint NoHistoryFormat = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    public static readonly uint NoCloudFormat = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");

    public ClipboardHistory()
    {
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });   // HWND_MESSAGE: usynlig, bare meldinger
        Native.AddClipboardFormatListener(Handle);
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Flush(); };
        retryTimer.Tick += (_, _) => { retryTimer.Stop(); Read(); };
    }

    /// Kryptert lagring mellom omstarter (null = av; den lagrede filen slettes da)
    public HistoryVault? Vault
    {
        get => vault;
        set
        {
            if (value == null) HistoryVault.Delete();
            vault = value;
            Flush();
        }
    }

    public void Restore()
    {
        if (vault?.Load() is { } saved)
        {
            items.Clear();
            items.AddRange(saved.Take(MaxItems).Select(t => new Clip(t, false)));
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_CLIPBOARDUPDATE)
        {
            retries = 0;
            Read();
        }
        base.WndProc(ref m);
    }

    void Read()
    {
        // Programmer som ber om å holdes utenfor overvåking (og våre egne innlimte hemmeligheter) hoppes over
        if (Native.IsClipboardFormatAvailable(ExcludeFormat)) return;
        string? text;
        try
        {
            if (!Clipboard.ContainsText()) return;
            text = Clipboard.GetText();
        }
        catch (ExternalException)
        {
            // Utklippstavlen er låst av programmet som nettopp skrev til den – prøv igjen straks
            if (++retries <= 5) retryTimer.Start();
            return;
        }
        if (string.IsNullOrEmpty(text)) return;
        Add(text, concealed: Native.IsClipboardFormatAvailable(NoHistoryFormat));
    }

    void Add(string text, bool concealed)
    {
        items.RemoveAll(c => c.Text == text);   // duplikater flyttes øverst
        items.Insert(0, new Clip(text, concealed));
        if (items.Count > MaxItems) items.RemoveRange(MaxItems, items.Count - MaxItems);
        Changed();
    }

    /// Flytter et element øverst (når det er brukt fra historikken)
    public void Promote(Clip c)
    {
        if (items.Remove(c)) { items.Insert(0, c); Changed(); }
    }

    public void Remove(string text)
    {
        if (items.RemoveAll(c => c.Text == text) > 0) Changed();
    }

    public void Clear()
    {
        items.Clear();
        Changed();
    }

    void Changed()
    {
        if (vault == null) return;
        saveTimer.Stop();
        saveTimer.Start();   // lagres 3 s etter siste endring
    }

    /// Skriver til disk nå (ved avslutning). Skjulte elementer lagres aldri.
    public void Flush()
    {
        saveTimer.Stop();
        vault?.Save(items.Where(c => !c.Concealed).Select(c => c.Text).ToList());
    }

    public void Dispose()
    {
        Flush();
        Native.RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}

/// Historikken kryptert med DPAPI i %APPDATA%\ClipTyper\history.bin. Nøkkelen er knyttet til
/// Windows-brukeren på denne maskinen; filen kan ikke leses av andre brukere eller på en annen PC.
/// Kan den ikke dekrypteres, starter historikken tom.
sealed class HistoryVault
{
    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                           "ClipTyper", "history.bin");
    static readonly byte[] entropy = Encoding.UTF8.GetBytes("ClipTyper.History.v1");

    public List<string>? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = Unprotect(File.ReadAllBytes(FilePath));
            if (plain == null) return null;
            try { return JsonSerializer.Deserialize<List<string>>(plain); }
            finally { Array.Clear(plain); }
        }
        catch { return null; }
    }

    public void Save(List<string> texts)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var plain = JsonSerializer.SerializeToUtf8Bytes(texts);
            var sealedBytes = Protect(plain);
            Array.Clear(plain);
            if (sealedBytes == null) return;
            var tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, sealedBytes);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* ikke kritisk – historikken finnes fortsatt i minnet */ }
    }

    public static void Delete()
    {
        try { File.Delete(FilePath); } catch { }
    }

    static byte[]? Protect(byte[] data) => Crypt(data, protect: true);
    static byte[]? Unprotect(byte[] data) => Crypt(data, protect: false);

    static byte[]? Crypt(byte[] data, bool protect)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var input = new Native.DATA_BLOB { cbData = data.Length, pbData = inHandle.AddrOfPinnedObject() };
            var ent = new Native.DATA_BLOB { cbData = entropy.Length, pbData = entHandle.AddrOfPinnedObject() };
            bool ok = protect
                ? Native.CryptProtectData(ref input, "ClipTyper", ref ent, IntPtr.Zero, IntPtr.Zero,
                                          Native.CRYPTPROTECT_UI_FORBIDDEN, out var output)
                : Native.CryptUnprotectData(ref input, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero,
                                            Native.CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) return null;
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                // Nullstill den ukrypterte kopien Windows laget før minnet frigjøres
                if (!protect) for (int i = 0; i < output.cbData; i++) Marshal.WriteByte(output.pbData, i, 0);
                Native.LocalFree(output.pbData);
            }
        }
        finally
        {
            inHandle.Free();
            entHandle.Free();
        }
    }
}
