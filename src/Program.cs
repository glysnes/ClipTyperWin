// ClipTyper for Windows – skriver innholdet på utklippstavlen som om du tastet det selv,
// for Remote Desktop-økter der innliming er sperret. Windows-utgaven av ClipTyper for Mac.
// Bygg med ./build.sh (på Mac, krever .NET SDK i ~/.dotnet)

namespace ClipTyper;

static class Program
{
    [STAThread]
    static void Main()
    {
        // Bare én ClipTyper om gangen – to ville kjempet om hurtigtastene
        using var mutex = new Mutex(true, @"Local\ClipTyper-SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("ClipTyper kjører allerede – se ikonet ved klokka.", "ClipTyper",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
