using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace ShengControlCenter;

public sealed partial class MainWindow : Window
{
    readonly Page[] pages = new Page[4];
    internal int CurrentPage { get; private set; } = -1;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        var (area, scale) = Native.WorkArea();
        int w = Math.Min(area.Right - area.Left, (int)(1100 * scale));
        int h = Math.Min(area.Bottom - area.Top, (int)(820 * scale));
        AppWindow.MoveAndResize(new RectInt32(area.Left + (area.Right - area.Left - w) / 2,
            area.Top + (area.Bottom - area.Top - h) / 2, w, h));
        App.Instance.SettingsChanged += ApplyTheme;
        ApplyTheme();
        AppWindow.Closing += (_, e) =>
        {
            if (App.Instance.Exiting) return;
            e.Cancel = true;
            Flush();
            AppWindow.Hide();
        };
    }

    internal void Flush() => (pages[1] as AudioEqPage)?.Flush();

    void ApplyTheme()
    {
        Root.RequestedTheme = App.Instance.Theme;
        ThemeIcon.Glyph = App.Instance.Config.IsDark ? "\uE706" : "\uE708";
        AppWindow.TitleBar.ButtonForegroundColor = App.Instance.Config.IsDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }

    void ChangeTheme(object sender, RoutedEventArgs args) => App.Instance.ToggleTheme();

    internal void ShowPage(int page)
    {
        Nav.SelectedItem = Nav.MenuItems[page];
        Activate();
        Native.ShowWindow(Native.Handle(this), 9);
        Native.SetForegroundWindow(Native.Handle(this));
    }

    void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        int page = Array.IndexOf(Program.Pages, item.Tag as string);
        if (page < 0) return;
        CurrentPage = page;
        Body.Content = pages[page] ??= page switch
        {
            1 => new AudioEqPage(),
            2 => new GraphicsCompatPage(),
            3 => new FpsHudPage(),
            _ => new HomePage()
        };
    }
}
