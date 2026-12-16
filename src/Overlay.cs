using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace ClipTyper;

/// Ett element i rullehjulet: stabil id gjennom økten, plass (negativ over, 0 = valgt, positiv under)
/// og teksten som vises på én linje når elementet ikke er valgt.
readonly record struct WheelItem(int Id, int Offset, string Text);

/// Alt overlayet viser. Bygges på nytt av Picker ved hver endring; hjulet animerer selv mellom tilstandene.
sealed class OverlayContent
{
    public string Title = "";
    public char Glyph;                                   // ikon for lista (Segoe Fluent Icons)
    public Color Tint;                                   // farge for lista: ramme, stripe, ikon, merkelapper
    public int Position, Total;                          // 0-basert plass og antall
    public string Body = "";                             // det valgte elementet
    public bool Highlight;                               // kort tekst (alias, funksjonsnavn) vises stort
    public bool Concealed;                               // skjult innhold – vises ikke
    public string Action = "";                           // hva som skjer når Ctrl+Shift slippes
    public char ActionGlyph;
    // Valg (Enter, kodemodus …), på eller av. Variants: alle tekster den kan vise, så bredden er fast.
    public List<(char Glyph, string Text, string[] Variants, bool On)> Flags = new();
    public List<WheelItem> Wheel = new();
    // Tastetopp + forklaring. Variants: alle forklaringer den kan vise, så bredden er fast.
    public List<(string Key, string Label, string[] Variants, bool Enabled)> Hints = new();
}

/// Flytende overlay som aldri tar fokus, ikke tar imot musen og ikke vises i skjermopptak.
/// Tegnes med GDI+ i et lagdelt vindu (per-piksel-gjennomsiktighet), som Mac-utgavens NSPanel.
///
/// Rullehjulet: et fast felt i midten (med fargestripen) og rader som ruller gjennom det, som når man
/// stiller alarm på iPhone. Hver rad har en flyttallsposisjon som animeres mot sin nye plass; tekst,
/// gjennomsiktighet og overgang mellom én linje og full visning regnes ut fra posisjonen.
sealed class Overlay : NativeWindow, IDisposable
{
    // Mål i logiske piksler (ganges med skjermskaleringen)
    const float W = 560, Pad = 20, Inner = W - 2 * Pad;
    const float FarH = 18, NearH = 22, FarGap = 4, NearGap = 8;
    const double RollSeconds = 0.7, FadeInSeconds = 0.12;

    sealed class Row
    {
        public int Id;
        public string Line = "";
        public float From, To;          // posisjon (plass i hjulet) før og etter animasjonen
        public bool Leaving;            // ruller ut og forsvinner
        public double Start;            // når animasjonen startet (sekunder)
        public float Pos(double now) => From + (To - From) * Ease(Progress(now, Start));
        public bool Done(double now) => Progress(now, Start) >= 1;
    }

    readonly Dictionary<int, Row> rows = new();
    readonly List<Row> leaving = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 15 };
    readonly Stopwatch clock = Stopwatch.StartNew();
    OverlayContent? content;
    float scale = 1, bandH = 72, height;
    int? top;                // overkanten holdes fast mens man blar
    bool visible;
    double shownAt;

    public Overlay()
    {
        CreateHandle(new CreateParams
        {
            Style = Native.WS_POPUP,
            ExStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST |
                      Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW,
        });
        Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);   // vises ikke i skjermopptak/-deling
        timer.Tick += (_, _) => Render();
    }

    double Now => clock.Elapsed.TotalSeconds;

    static double Progress(double now, double start) => Math.Clamp((now - start) / RollSeconds, 0, 1);

    /// Samme kurve som på Mac: cubic-bezier(0.2, 0.8, 0.25, 1) – rask start, lang og myk innbremsing
    static float Ease(double x)
    {
        const double x1 = 0.2, y1 = 0.8, x2 = 0.25, y2 = 1;
        double t = x;
        for (int i = 0; i < 8; i++)   // Newton: finn t der kurvens x = x
        {
            double cx = Bez(t, x1, x2) - x;
            double d = BezD(t, x1, x2);
            if (Math.Abs(d) < 1e-6) break;
            t = Math.Clamp(t - cx / d, 0, 1);
        }
        return (float)Bez(t, y1, y2);
    }

    static double Bez(double t, double p1, double p2) =>
        3 * (1 - t) * (1 - t) * t * p1 + 3 * (1 - t) * t * t * p2 + t * t * t;

    static double BezD(double t, double p1, double p2) =>
        3 * (1 - t) * (1 - t) * p1 + 6 * (1 - t) * t * (p2 - p1) + 3 * t * t * (1 - p2);

    // MARK: Oppdatering

    /// animated: radene glir til nye plasser (neste, fjern); ellers oppdateres de på stedet
    public void Show(OverlayContent c, bool animated)
    {
        bool first = !visible;
        content = c;
        if (first)
        {
            rows.Clear();
            leaving.Clear();
            fullTexts.Clear();
            height = 0;
            top = null;
            bandH = c.Highlight ? 60 : 72;   // fast høyde per liste; lang tekst kuttes med «…»
            scale = DpiScale();
        }
        var center = c.Wheel.FirstOrDefault(i => i.Offset == 0);
        fullTexts[center.Id] = (c.Body, c.Concealed);
        UpdateRows(c.Wheel, animated && !first);
        if (first)
        {
            visible = true;
            shownAt = Now;
            Render();
            ShowWindow(Handle, 4);   // SW_SHOWNOACTIVATE
        }
        else Render();
        timer.Start();
    }

    public void Hide()
    {
        if (!visible) return;
        visible = false;
        timer.Stop();
        ShowWindow(Handle, 0);   // SW_HIDE
        content = null;
        rows.Clear();
        leaving.Clear();
        fullTexts.Clear();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    void UpdateRows(List<WheelItem> items, bool animated)
    {
        double now = Now;
        var next = new Dictionary<int, Row>();
        foreach (var item in items)
        {
            // En rad som bare flytter ett hakk, glir dit. Hopper den lenger (lista går rundt), rulles
            // den gamle ut og en ny ruller inn nedenfra.
            if (rows.TryGetValue(item.Id, out var r) && (!animated || Math.Abs(r.To - item.Offset) <= 1))
            {
                rows.Remove(item.Id);
                float pos = animated ? r.Pos(now) : item.Offset;
                r.From = pos;
                r.To = item.Offset;
                r.Start = now;
            }
            else
            {
                float from = animated ? item.Offset + 1 : item.Offset;
                r = new Row { Id = item.Id, From = from, To = item.Offset, Start = now };
            }
            r.Line = OneLine(item.Text);
            next[item.Id] = r;
        }
        foreach (var gone in rows.Values)
        {
            float pos = gone.Pos(now);
            gone.From = pos;
            gone.To = pos - 1;   // ruller opp og ut
            gone.Leaving = true;
            gone.Start = animated ? now : now - RollSeconds;
            leaving.Add(gone);
        }
        rows.Clear();
        foreach (var kv in next) rows[kv.Key] = kv.Value;
    }

    static string OneLine(string s)
    {
        var parts = s.Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0);
        var line = string.Join(" ⏎ ", parts);
        return line.Length == 0 ? "(bare mellomrom)" : line.Length > 300 ? line[..300] : line;
    }

    float DpiScale()
    {
        var p = Cursor.Position;
        var mon = Native.MonitorFromPoint(new Native.POINT { X = p.X, Y = p.Y }, 2);   // MONITOR_DEFAULTTONEAREST
        return Native.GetDpiForMonitor(mon, 0, out var dpi, out _) == 0 ? dpi / 96f : 1f;
    }

    // MARK: Tegning

    void Render()
    {
        if (content is not { } c) return;
        double now = Now;
        leaving.RemoveAll(r => r.Done(now));
        bool animating = rows.Values.Any(r => !r.Done(now)) || leaving.Count > 0 || now - shownAt < FadeInSeconds;
        if (!animating) timer.Stop();

        float s = scale;
        int w = (int)Math.Ceiling(W * s);
        float needed = MeasureHeight(c);
        height = Math.Max(height, needed);   // høyden krymper aldri i løpet av en økt
        int h = (int)Math.Ceiling(height * s);

        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(s, s);
            Draw(g, c, now);
        }

        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        top ??= screen.Top + (int)(screen.Height * 0.2);
        int x = screen.Left + (screen.Width - w) / 2;
        int y = Math.Min(top.Value, screen.Bottom - h - 12);
        byte alpha = (byte)(255 * Math.Clamp((now - shownAt) / FadeInSeconds, 0, 1));
        Present(bmp, x, y, alpha);
    }

    void Present(Bitmap bmp, int x, int y, byte alpha)
    {
        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        IntPtr memDc = Native.CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = Native.SelectObject(memDc, hBmp);
        try
        {
            var pos = new Native.POINT { X = x, Y = y };
            var size = new Native.SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new Native.POINT();
            var blend = new Native.BLENDFUNCTION
            {
                BlendOp = Native.AC_SRC_OVER, SourceConstantAlpha = alpha, AlphaFormat = Native.AC_SRC_ALPHA,
            };
            Native.UpdateLayeredWindow(Handle, screenDc, ref pos, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(hBmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // Oppsett ovenfra: topptekst, hjul, skillelinje, handlingslinje, taster
    const float TopPad = 16, BottomPad = 18, Gap = 14, HeaderH = 26, ActionH = 24, HintH = 20, HintVGap = 7;
    float WheelH => 2 * (FarH + FarGap + NearH + NearGap) + bandH;

    float MeasureHeight(OverlayContent c)
    {
        int hintRows;
        using (var bmp = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(bmp)) hintRows = LayoutHints(g, c).Max(h => h.Row) + 1;
        return TopPad + HeaderH + Gap + WheelH + Gap + 1 + Gap + ActionH + Gap
               + hintRows * HintH + (hintRows - 1) * HintVGap + BottomPad;
    }

    void Draw(Graphics g, OverlayContent c, double now)
    {
        // Bakgrunn: mørk, avrundet, med ramme i listas farge
        var bounds = new RectangleF(0.75f, 0.75f, W - 1.5f, height - 1.5f);
        using (var path = Rounded(bounds, 16))
        {
            using var bg = new SolidBrush(Color.FromArgb(242, 22, 22, 24));
            g.FillPath(bg, path);
            using var border = new Pen(Color.FromArgb(217, c.Tint), 1.5f);
            g.DrawPath(border, path);
        }

        float y = TopPad;
        DrawHeader(g, c, y);
        y += HeaderH + Gap;
        DrawWheel(g, c, y, now);
        y += WheelH + Gap;
        using (var line = new SolidBrush(Color.FromArgb(23, 255, 255, 255)))
            g.FillRectangle(line, Pad, y, Inner, 1);
        y += 1 + Gap;
        DrawAction(g, c, y);
        y += ActionH + Gap;
        DrawHints(g, c, y);
    }

    void DrawHeader(Graphics g, OverlayContent c, float y)
    {
        using (var path = Rounded(new RectangleF(Pad, y, 26, 26), 7))
        using (var fill = new SolidBrush(Color.FromArgb(51, c.Tint)))
            g.FillPath(fill, path);
        DrawGlyph(g, c.Glyph, 13, c.Tint, new RectangleF(Pad, y, 26, 26));

        // Tittel i store bokstaver med litt luft mellom tegnene
        using (var font = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(Color.White))
        {
            float x = Pad + 36;
            foreach (char ch in c.Title.ToUpperInvariant())
            {
                var str = ch.ToString();
                g.DrawString(str, font, brush, x, y + 13 - font.GetHeight(g) / 2, StringFormat.GenericTypographic);
                x += g.MeasureString(str, font, 100, StringFormat.GenericTypographic).Width + 1.4f;
            }
        }

        // «3 / 12» låst til høyre kant, prikkene rett til venstre for den
        const float counterW = 52;
        using (var font = new Font("Segoe UI Semibold", 12, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(Color.FromArgb(140, 255, 255, 255)))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
            g.DrawString($"{c.Position + 1} / {c.Total}", font, brush, new RectangleF(W - Pad - counterW, y, counterW, 26), fmt);

        if (c.Total > 1 && c.Total <= 20)
        {
            float x = W - Pad - counterW - 8;
            for (int i = c.Total - 1; i >= 0; i--)
            {
                bool current = i == c.Position;
                float dw = current ? 14 : 6;
                x -= dw;
                using var path = Rounded(new RectangleF(x, y + 10, dw, 6), 3);
                using var b = new SolidBrush(current ? c.Tint : Color.FromArgb(51, 255, 255, 255));
                g.FillPath(b, path);
                x -= 4;
            }
        }
    }

    /// Midten av plass k i hjulet (0 = feltet), regnet fra hjulets overkant; mellom plassene interpoleres det
    float SlotCenter(float p)
    {
        int k0 = (int)Math.Floor(p);
        float f = p - k0;
        return Lerp(Slot(k0), Slot(k0 + 1), f);
    }

    float Slot(int k)
    {
        float d = 0;
        int a = Math.Abs(k);
        if (a >= 1) d = bandH / 2 + NearGap + NearH / 2;
        if (a >= 2) d += NearH / 2 + FarGap + FarH / 2;
        if (a >= 3) d += (a - 2) * (FarH + FarGap);
        return WheelH / 2 + (k < 0 ? -d : d);
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// Hvor synlig én-linjeteksten er på plass p (usynlig i feltet, svakere jo lenger ut)
    static float LineAlpha(float p)
    {
        float[] table = { 0, 0.6f, 0.28f, 0f, 0f };
        float a = Math.Min(Math.Abs(p), 3.999f);
        int i = (int)a;
        return Lerp(table[i], table[i + 1], a - i);
    }

    void DrawWheel(Graphics g, OverlayContent c, float wy, double now)
    {
        var area = new RectangleF(Pad, wy, Inner, WheelH);

        // Feltet i midten står stille; radene ruller gjennom det
        var band = new RectangleF(Pad, wy + WheelH / 2 - bandH / 2, Inner, bandH);
        using (var path = Rounded(band, 10))
        {
            using var fill = new SolidBrush(Color.FromArgb(18, 255, 255, 255));
            g.FillPath(fill, path);
            using var border = new Pen(Color.FromArgb(15, 255, 255, 255), 1);
            g.DrawPath(border, path);
            var state = g.Save();
            g.SetClip(path);
            using var bar = new SolidBrush(c.Tint);
            g.FillRectangle(bar, band.X, band.Y, 4, band.Height);
            g.Restore(state);
        }

        var saved = g.Save();
        g.SetClip(area);
        using var lineFont = new Font("Segoe UI Semibold", 13.5f, GraphicsUnit.Pixel);
        using var fmt = new StringFormat(StringFormatFlags.NoWrap)
        {
            Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center,
        };
        foreach (var r in rows.Values.Concat(leaving))
        {
            float p = r.Pos(now);
            float cy = wy + SlotCenter(p);
            // Toner ut mot over- og underkanten, så rader som ruller inn og ut kommer og går mykt
            float edge = Math.Clamp(Math.Min(cy - wy, wy + WheelH - cy) / FarH, 0, 1);
            float fade = r.Leaving ? 1 - Ease(Progress(now, r.Start)) : 1;
            float lineA = LineAlpha(p) * edge * fade;
            if (lineA > 0.01f)
            {
                using var brush = new SolidBrush(Color.FromArgb((int)(255 * lineA), 255, 255, 255));
                g.DrawString(r.Line, lineFont, brush, new RectangleF(Pad + 20, cy - 12, Inner - 34, 24), fmt);
            }
            // Full visning toner inn når raden nærmer seg feltet og ut når den forlater det
            float fullA = Math.Clamp(1 - Math.Abs(p), 0, 1) * fade;
            if (fullA > 0.01f && fullTexts.TryGetValue(r.Id, out var t)) DrawBody(g, c, t.Body, t.Concealed, cy, fullA);
        }
        g.Restore(saved);
    }

    /// Teksten til elementer som har vært valgt i økten, så den fulle visningen kan tones ut når
    /// raden ruller videre (Picker sender bare med teksten til det valgte elementet)
    readonly Dictionary<int, (string Body, bool Concealed)> fullTexts = new();

    /// Innholdet til et element i feltet: stort navn, låst innhold, kode (monospace) eller vanlig tekst
    void DrawBody(Graphics g, OverlayContent c, string body, bool concealed, float cy, float alpha)
    {
        float x = Pad + 20, width = Inner - 34;
        int A(float a) => (int)(255 * a * alpha);

        if (concealed)
        {
            DrawGlyph(g, (char)0xE72E, 13, Color.FromArgb(A(1), c.Tint), new RectangleF(x, cy - 10, 16, 20));
            using var f = new Font("Segoe UI Semibold", 15, GraphicsUnit.Pixel);
            using var b = new SolidBrush(Color.FromArgb(A(0.75f), 255, 255, 255));
            using var fmt = new StringFormat { LineAlignment = StringAlignment.Center };
            g.DrawString("Skjult innhold", f, b, new RectangleF(x + 24, cy - 12, width - 24, 24), fmt);
            return;
        }
        if (c.Highlight)
        {
            using var f = new Font("Segoe UI Semibold", 22, GraphicsUnit.Pixel);
            using var b = new SolidBrush(Color.FromArgb(A(1), 255, 255, 255));
            using var fmt = new StringFormat(StringFormatFlags.NoWrap)
            {
                Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center,
            };
            g.DrawString(body, f, b, new RectangleF(x, cy - 16, width, 32), fmt);
            return;
        }

        string trimmed = body.Trim();
        if (trimmed.Length == 0)
        {
            using var f = new Font("Segoe UI", 14, FontStyle.Italic, GraphicsUnit.Pixel);
            using var b = new SolidBrush(Color.FromArgb(A(0.5f), 255, 255, 255));
            using var fmt = new StringFormat { LineAlignment = StringAlignment.Center };
            g.DrawString("(bare mellomrom)", f, b, new RectangleF(x, cy - 12, width, 24), fmt);
            return;
        }

        using var brush = new SolidBrush(Color.FromArgb(A(0.94f), 255, 255, 255));
        bool code = body.Contains('\n') || body.Contains('\t');
        if (code)
        {
            // Flere linjer eller tabulator ser ut som kode: monospace bevarer innrykket. Maks 3 linjer.
            var lines = body.Replace("\r", "").Replace("\t", "    ").Split('\n')
                            .SkipWhile(l => l.Trim().Length == 0).ToList();
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            bool more = lines.Count > 3;
            lines = lines.Take(3).ToList();
            if (more) lines[^1] += " …";
            using var f = new Font(MonoFamily(), 12, GraphicsUnit.Pixel);
            float lh = f.GetHeight(g);
            float y0 = cy - lh * lines.Count / 2;
            using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
            for (int i = 0; i < lines.Count; i++)
                g.DrawString(lines[i], f, brush, new RectangleF(x, y0 + i * lh, width, lh), fmt);
        }
        else
        {
            // Vanlig tekst: maks 2 linjer, kuttes med «…»
            using var f = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
            float lh = f.GetHeight(g);
            var measured = g.MeasureString(trimmed, f, (int)width);
            float th = Math.Min(measured.Height, lh * 2);
            using var fmt = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
            g.DrawString(trimmed.Length > 600 ? trimmed[..600] : trimmed, f, brush,
                         new RectangleF(x, cy - th / 2, width, th + 1), fmt);
        }
    }

    static string MonoFamily() =>
        FontFamily.Families.Any(f => f.Name == "Cascadia Mono") ? "Cascadia Mono" : "Consolas";

    /// «Slipp Ctrl+Shift  →  Lim inn» til venstre, aktive valg som merkelapper til høyre på samme linje
    void DrawAction(Graphics g, OverlayContent c, float y)
    {
        float cy = y + ActionH / 2;
        DrawGlyph(g, c.ActionGlyph, 14, c.Tint, new RectangleF(Pad, y, 18, ActionH));
        float x = Pad + 27;
        using var small = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        using var big = new Font("Segoe UI Semibold", 15, GraphicsUnit.Pixel);
        x = DrawText(g, "Slipp Ctrl+Shift", small, Color.FromArgb(140, 255, 255, 255), x, cy) + 10;
        x = DrawText(g, "→", small, Color.FromArgb(90, 255, 255, 255), x, cy) + 10;
        DrawText(g, c.Action, big, Color.White, x, cy);

        // Merkelappene legges fra høyre kant og innover, på faste plasser: i listas farge når valget er på,
        // som en svak kontur når det er av
        float right = W - Pad;
        using var chipFont = new Font("Segoe UI Semibold", 11.5f, GraphicsUnit.Pixel);
        for (int i = c.Flags.Count - 1; i >= 0; i--)
        {
            var (glyph, text, variants, on) = c.Flags[i];
            var fg = on ? Blend(c.Tint, Color.White, 0.35f) : Color.FromArgb(77, 255, 255, 255);
            float tw = WidestText(g, text, variants, chipFont);
            float cw = 9 + 12 + 5 + tw + 10;
            var rect = new RectangleF(right - cw, cy - 10, cw, 20);
            using (var path = Rounded(rect, 10))
            {
                if (on)
                {
                    using var fill = new SolidBrush(Color.FromArgb(51, c.Tint));
                    g.FillPath(fill, path);
                }
                using var border = new Pen(on ? Color.FromArgb(140, c.Tint) : Color.FromArgb(31, 255, 255, 255), 1);
                g.DrawPath(border, path);
            }
            DrawGlyph(g, glyph, 10, fg, new RectangleF(rect.X + 9, rect.Y, 12, 20));
            DrawText(g, text, chipFont, fg, rect.X + 9 + 12 + 5, cy);
            right = rect.X - 6;
        }
    }

    /// Tastetopper med forklaring, lagt etter hverandre og brutt til ny rad når bredden er brukt opp
    List<(float X, int Row, float KeyW, string Key, string Label, bool Enabled)> LayoutHints(Graphics g, OverlayContent c)
    {
        var result = new List<(float, int, float, string, string, bool)>();
        using var keyFont = new Font("Segoe UI Semibold", 11, GraphicsUnit.Pixel);
        using var labelFont = new Font("Segoe UI", 11.5f, GraphicsUnit.Pixel);
        float x = 0;
        int row = 0;
        foreach (var (key, label, variants, enabled) in c.Hints)
        {
            float kw = Math.Max(22, g.MeasureString(key, keyFont, 200, StringFormat.GenericTypographic).Width + 12);
            float lw = WidestText(g, label, variants, labelFont);   // fast bredde, så nabotastene ikke flytter seg
            float total = kw + 6 + lw;
            if (x > 0 && x + total > Inner) { row++; x = 0; }
            result.Add((x, row, kw, key, label, enabled));
            x += total + 14;
        }
        if (result.Count == 0) result.Add((0, 0, 0, "", "", false));
        return result;
    }

    void DrawHints(Graphics g, OverlayContent c, float y0)
    {
        using var keyFont = new Font("Segoe UI Semibold", 11, GraphicsUnit.Pixel);
        using var labelFont = new Font("Segoe UI", 11.5f, GraphicsUnit.Pixel);
        foreach (var (hx, row, kw, key, label, enabled) in LayoutHints(g, c))
        {
            if (key.Length == 0) continue;
            float a = enabled ? 1 : 0.35f;   // dempet når tasten ikke gjelder akkurat nå
            float x = Pad + hx, y = y0 + row * (HintH + HintVGap), cy = y + HintH / 2;
            var cap = new RectangleF(x, cy - 9, kw, 18);
            using (var path = Rounded(cap, 5))
            {
                using var fill = new SolidBrush(Color.FromArgb((int)(33 * a), 255, 255, 255));
                g.FillPath(fill, path);
                using var border = new Pen(Color.FromArgb((int)(51 * a), 255, 255, 255), 1);
                g.DrawPath(border, path);
            }
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var kb = new SolidBrush(Color.FromArgb((int)(255 * a), 255, 255, 255)))
                g.DrawString(key, keyFont, kb, cap, fmt);
            DrawText(g, label, labelFont, Color.FromArgb((int)(158 * a), 255, 255, 255), x + kw + 6, cy);
        }
    }

    // MARK: Hjelpere

    /// Bredden til den lengste av teksten og variantene
    static float WidestText(Graphics g, string text, string[] variants, Font f) =>
        variants.Append(text).Max(s => g.MeasureString(s, f, 300, StringFormat.GenericTypographic).Width);

    /// Tegner tekst vertikalt sentrert på cy; returnerer høyre kant
    static float DrawText(Graphics g, string s, Font f, Color color, float x, float cy)
    {
        using var b = new SolidBrush(color);
        var size = g.MeasureString(s, f, 1000, StringFormat.GenericTypographic);
        g.DrawString(s, f, b, x, cy - size.Height / 2, StringFormat.GenericTypographic);
        return x + size.Width;
    }

    static string? iconFamily;

    static void DrawGlyph(Graphics g, char glyph, float size, Color color, RectangleF rect)
    {
        iconFamily ??= FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        using var f = new Font(iconFamily, size, GraphicsUnit.Pixel);
        using var b = new SolidBrush(color);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph.ToString(), f, b, rect, fmt);
    }

    static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Color Blend(Color a, Color b, float t) =>
        Color.FromArgb((int)Lerp(a.R, b.R, t), (int)Lerp(a.G, b.G, t), (int)Lerp(a.B, b.B, t));

    public void Dispose()
    {
        timer.Dispose();
        DestroyHandle();
    }
}
