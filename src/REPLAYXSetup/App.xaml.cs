using System;
using System.Linq;
using System.Windows;

namespace REPLAYXSetup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool uninstall = e.Args.Any(a =>
            a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));
        bool silent = e.Args.Any(a =>
            a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/quiet", StringComparison.OrdinalIgnoreCase));

        if (silent)
        {
            // Stille modus: geen venster, alleen een melding bij een fout.
            int code = SetupWindow.RunSilent(uninstall);
            Shutdown(code);
            return;
        }

        var window = new SetupWindow(uninstall);
        MainWindow = window;
        window.Show();
    }
}
