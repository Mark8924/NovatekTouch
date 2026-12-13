using System;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ShengControlCenter;

public sealed partial class TrayFlyoutWindow : Window
{
    readonly App app = App.Instance;
    readonly QuickSettings quick;
    readonly HudOptions hud;
    readonly double createdScale;
    bool allowClose, disposed;
    internal long LastDeactivatedTick { get; private set; }

    public TrayFlyoutWindow(double scale = 0)
    {
        createdScale = scale > 0 ? scale : Native.WorkArea().Scale;
        InitializeComponent();
        Native.Floating(this, false);
        quick = new QuickSettings(Resolution, RefreshRate, Scaling, Output, Surface, Performance, true);
        hud = new HudOptions(Master, Metrics, true);
        app.SettingsChanged += ApplyTheme;
        app.StatsChanged += ReadBattery;
        app.DeviceChanged += ReadError;
        Activated += (_, args) =>
        {
            if (!app.Exiting && !disposed && args.WindowActivationState == WindowActivationState.Deactivated)
            {
                LastDeactivatedTick = Environment.TickCount64;
                AppWindow.Hide();
            }
        };
        AppWindow.Closing += (_, args) =>
        {
            if (app.Exiting || allowClose) return;
            args.Cancel = true;
            AppWindow.Hide();
        };
        ApplyTheme();
        ReadBattery();
        ReadError();
    }

    internal bool NeedsRecreate(double currentScale)
    {
        if (disposed) return true;
        if (Math.Abs(createdScale - currentScale) > 0.01) return true;
        uint winDpi = Native.GetDpiForWindow(Native.Handle(this));
        if (winDpi > 0 && Math.Abs(winDpi / 96d - currentScale) > 0.01) return true;
        if (Root.XamlRoot is { } xr && Math.Abs(xr.RasterizationScale - currentScale) > 0.01) return true;
        return false;
    }

    internal void DisposeWindow()
    {
        if (disposed) return;
        disposed = true;
        allowClose = true;
        app.SettingsChanged -= ApplyTheme;
        app.StatsChanged -= ReadBattery;
        app.DeviceChanged -= ReadError;
        quick.Dispose();
        hud.Dispose();
        Close();
    }

    void ReadBattery() => Battery.Text = app.Stats?.Battery ?? "--";
    void ReadError()
    {
        ErrorText.Text = app.HardwareError ?? "";
        ErrorText.Visibility = ErrorText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowPanel()
    {
        var (area, monitor, scale) = Native.WorkAreaWithMonitor();
        int edge = Native.TaskbarEdge(monitor, area);
        int margin = Math.Max(8, (int)Math.Round(12 * scale));
        int w = Math.Min((int)Math.Round(456 * scale), area.Right - area.Left - 2 * margin);
        int h = Math.Min((int)Math.Round(814 * scale), area.Bottom - area.Top - 2 * margin);
        int x = edge == 0 ? area.Left + margin : area.Right - w - margin;
        int y = edge == 1 ? area.Top + margin : area.Bottom - h - margin;
        Scroller.ChangeView(null, 0, null, true);
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        Native.ApplyWindowChrome(this, app.Config.IsDark);
        Activate();
        Native.SetForegroundWindow(Native.Handle(this));
    }

    void ApplyTheme()
    {
        Root.RequestedTheme = app.Theme;
        ThemeIcon.Glyph = app.Config.IsDark ? "\uE706" : "\uE708";
        Native.ApplyWindowChrome(this, app.Config.IsDark);
    }

    void ChangeTheme(object sender, RoutedEventArgs e) => app.ToggleTheme();
    void Open(object sender, RoutedEventArgs e) => app.Open(0);
    void Audio(object sender, RoutedEventArgs e) => app.Open(1);
    void Graphics(object sender, RoutedEventArgs e) => app.Open(2);
    void Quit(object sender, RoutedEventArgs e) => app.ExitApp();
}
