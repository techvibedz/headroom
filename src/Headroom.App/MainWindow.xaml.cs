using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Headroom.App.ViewModels;
using Forms = System.Windows.Forms;

namespace Headroom.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Forms.NotifyIcon _tray;
    private bool _exiting;

    public MainWindow(bool startHidden = false)
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Headroom", null, (_, _) => ShowFromTray());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray = new Forms.NotifyIcon
        {
            Icon = AppIcon(),
            Text = "Headroom",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        _vm.TrayNotify = msg =>
        {
            if (IsVisible) return;
            _tray.BalloonTipTitle = "Headroom";
            _tray.BalloonTipText = msg.Length > 250 ? msg[..250] + "…" : msg;
            _tray.ShowBalloonTip(4000);
        };
        _vm.ExitRequested = ExitApp;

        if (startHidden) _vm.SetHidden(true);

        SourceInitialized += (_, _) => ApplyWindowFrame();
        StateChanged += (_, _) => OnStateChanged();
        Closing += OnClosing;
        // Stops the ETW session — important, or it lingers until the next run replaces it.
        Closed += (_, _) =>
        {
            _tray.Visible = false;
            _tray.Dispose();
            _vm.Dispose();
            Application.Current.Shutdown();
        };
    }

    public void ShowPage(int page) => _vm.SelectedTab = page;

    // ---- Custom chrome ----------------------------------------------------------------

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    /// <summary>Dark frame, rounded corners and a border that matches the app (Windows 11; ignored on 10).</summary>
    private void ApplyWindowFrame()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1, round = DWMWCP_ROUND, border = 0x00382822; // COLORREF (BGR) of #222838
        try
        {
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>A maximized chrome-less window extends past the screen by the frame width; pad it back in.</summary>
    private void OnStateChanged()
    {
        if (WindowState == WindowState.Maximized)
        {
            var dpi = (uint)Math.Round(96 * PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 96);
            double px;
            try { px = GetSystemMetricsForDpi(32 /*SM_CXFRAME*/, dpi) + GetSystemMetricsForDpi(92 /*SM_CXPADDEDBORDER*/, dpi); }
            catch (EntryPointNotFoundException) { px = 8 * dpi / 96.0; }
            var dip = px * 96.0 / dpi;
            Root.BorderThickness = new Thickness(dip);
            Root.BorderBrush = Root.Background;
            MaxButton.Content = "";
            MaxButton.ToolTip = "Restore";
        }
        else
        {
            Root.BorderThickness = new Thickness(0);
            MaxButton.Content = "";
            MaxButton.ToolTip = "Maximize";
        }
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ---- Tray -------------------------------------------------------------------------

    private static System.Drawing.Icon AppIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } p && System.Drawing.Icon.ExtractAssociatedIcon(p) is { } i) return i;
        }
        catch { /* fall through */ }
        return System.Drawing.SystemIcons.Application;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting || !_vm.KeepRunningInTray) return;
        e.Cancel = true;
        Hide();
        _vm.SetHidden(true);
        _tray.BalloonTipTitle = "Headroom is still running";
        _tray.BalloonTipText = "Game profiles keep working. Right-click the tray icon → Exit to quit.";
        _tray.ShowBalloonTip(3000);
    }

    private void ShowFromTray()
    {
        _vm.SetHidden(false);
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }
}
