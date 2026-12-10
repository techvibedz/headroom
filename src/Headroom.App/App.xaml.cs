using System.Windows;
using Headroom.Core.Update;

namespace Headroom.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // After a self-update the new exe is started by the old one; let the old one finish shutting down
        // (it owns the ETW session and the tray icon) before this one starts its own.
        Updater.WaitForPrevious(e.Args, TimeSpan.FromSeconds(15));

        // ShutdownMode is explicit so the app can live in the tray; MainWindow calls Shutdown when it really exits.
        var startHidden = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        var w = new MainWindow(startHidden);
        // "--page N" opens a specific page (used by shortcuts and for screenshots).
        var pi = Array.FindIndex(e.Args, a => a.Equals("--page", StringComparison.OrdinalIgnoreCase));
        if (pi >= 0 && pi + 1 < e.Args.Length && int.TryParse(e.Args[pi + 1], out var page)) w.ShowPage(page);
        MainWindow = w;
        if (!startHidden) w.Show();
    }
}
