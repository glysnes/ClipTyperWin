using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;

namespace ClipTyper;

/// Ikonene ved klokka tegnes i koden (ingen bildefiler): et tastatur når appen venter,
/// tall under nedtellingen og et gult tastatur mens det skrives.
static class TrayIcons
{
    /// Oppgavelinjen kan være lys eller mørk – ikonet må ha motsatt farge
    static bool LightTaskbar()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }

    static Color Foreground => LightTaskbar() ? Color.FromArgb(30, 30, 30) : Color.White;
    static readonly Color Busy = Color.FromArgb(255, 204, 0);   // samme gule som historikken på Mac

    // Tastatur-symbolet i Windows' ikonfonter (Segoe Fluent Icons på Windows 11, MDL2 på 10)
    const string KeyboardGlyph = "\uE765";

    public static Icon Idle() => Glyph(KeyboardGlyph, Foreground);
    public static Icon Typing() => Glyph(KeyboardGlyph, Busy);
    public static Icon Countdown(int n) => Text(n.ToString(), Busy);

    static int Size => SystemInformation.SmallIconSize.Width;   // følger skjermskaleringen

    static Icon Glyph(string glyph, Color color)
    {
        var family = FontFamily.Families.FirstOrDefault(f => f.Name == "Segoe Fluent Icons")
                     ?? FontFamily.Families.FirstOrDefault(f => f.Name == "Segoe MDL2 Assets");
        return family == null ? Text("CT", color) : Draw(glyph, new Font(family, Size * 0.72f, GraphicsUnit.Pixel), color);
    }

    static Icon Text(string s, Color color) =>
        Draw(s, new Font("Segoe UI", Size * (s.Length > 1 ? 0.55f : 0.8f), FontStyle.Bold, GraphicsUnit.Pixel), color);

    static Icon Draw(string s, Font font, Color color)
    {
        int size = Size;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        using (font)
        using (var brush = new SolidBrush(color))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(s, font, brush, new RectangleF(0, 0, size, size), fmt);
        }
        // Icon.FromHandle eier ikke håndtaket – kopier, og frigjør originalen
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { Native.DestroyIcon(h); }
    }
}
