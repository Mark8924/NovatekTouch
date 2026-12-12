using System;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ShengControlCenter;

public sealed partial class TrayFlyoutWindow : Window
{
    readonly App app = App.Instance;

    public TrayFlyoutWindow()
    {
        InitializeComponent();
        Native.Floating(this, false);
        new QuickSettings(Resolution, RefreshRate, Output, Surface, Performance, true);
        new HudOptions(Master, Metrics, true);
        app.SettingsChanged += ApplyTheme;
        app.StatsChanged += ReadBattery;
        app.DeviceChanged += ReadError;
        Activated += (_, args) =>
        {
            if (!app.Exiting && args.WindowActivationState == WindowActivationState.Deactivated)
                AppWindow.Hide();
        };
        AppWindow.Closing += (_, args) =>
        {
            if (app.Exiting) return;
            args.Cancel = true;
            AppWindow.Hide();
        };
        ApplyTheme();
        ReadBattery();
        ReadError();
    }

    void ReadBattery() => Battery.Text = app.Stats?.Battery ?? "--";
    void ReadError()
    {
        ErrorText.Text = app.HardwareError ?? "";
        ErrorText.Visibility = ErrorText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowPanel()
    {
        var (area, scale) = Native.WorkArea();
        const int margin = 12;
        int w = Math.Min((int)Math.Round(468 * scale), area.Right - area.Left - 2 * margin);
        int h = Math.Min((int)Math.Round(736 * scale), area.Bottom - area.Top - 2 * margin);
        AppWindow.MoveAndResize(new RectInt32(area.Right - w - margin, area.Bottom - h - margin, w, h));
        Activate();
        Native.SetForegroundWindow(Native.Handle(this));
    }

    void ApplyTheme()
    {
        Root.RequestedTheme = app.Theme;
        ThemeIcon.Glyph = app.Config.IsDark ? "\uE706" : "\uE708";
    }

    void ChangeTheme(object sender, RoutedEventArgs e) => app.ToggleTheme();
    void Open(object sender, RoutedEventArgs e) => app.Open(0);
    void Audio(object sender, RoutedEventArgs e) => app.Open(1);
    void Graphics(object sender, RoutedEventArgs e) => app.Open(2);
    void Quit(object sender, RoutedEventArgs e) => app.ExitApp();
}
