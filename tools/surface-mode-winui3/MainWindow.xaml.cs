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
        bool dark = App.Instance.Config.IsDark;
        Root.RequestedTheme = App.Instance.Theme;
        ThemeIcon.Glyph = dark ? "\uE706" : "\uE708";
        var tb = AppWindow.TitleBar;
        tb.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        tb.ButtonHoverForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        tb.ButtonPressedForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        tb.ButtonInactiveForegroundColor = dark
            ? Windows.UI.Color.FromArgb(255, 160, 160, 160)
            : Windows.UI.Color.FromArgb(255, 110, 110, 110);
        Native.ApplyWindowChrome(this, dark);
    }

    void ChangeTheme(object sender, RoutedEventArgs args) => App.Instance.ToggleTheme();

    internal void ShowPage(int page)
    {
        Nav.SelectedItem = Nav.MenuItems[page];
        Activate();
        nint h = Native.Handle(this);
        Native.ShowWindow(h, Native.IsIconic(h) ? 9 : 5);
        EnsureInWorkArea();
        Native.SetForegroundWindow(h);
    }

    internal void EnsureInWorkArea()
    {
        if (Native.IsZoomed(Native.Handle(this))) return;
        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        var (area, scale) = Native.WorkArea(pos);
        int maxW = Math.Max(320, area.Right - area.Left);
        int maxH = Math.Max(320, area.Bottom - area.Top);
        int w = Math.Min(size.Width > 0 ? size.Width : (int)(1100 * scale), maxW);
        int h = Math.Min(size.Height > 0 ? size.Height : (int)(820 * scale), maxH);
        int x = Math.Clamp(pos.X, area.Left, Math.Max(area.Left, area.Right - w));
        int y = Math.Clamp(pos.Y, area.Top, Math.Max(area.Top, area.Bottom - h));
        if (x != pos.X || y != pos.Y || w != size.Width || h != size.Height)
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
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
