using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace ShengControlCenter;

public sealed partial class FpsHudWindow : Window
{
    readonly App app = App.Instance;
    uint? pointer;
    Point offset;
    readonly DispatcherTimer resize = new() { Interval = TimeSpan.FromMilliseconds(16) };
    RectInt32 start, target;
    long started;
    double targetDpi, targetZoom;
    readonly double createdScale;
    bool disposed;
    bool? lastDark;
    (int Width, int Height, bool Locked, int Opacity) previous;

    public FpsHudWindow(double scale = 0)
    {
        createdScale = scale > 0 ? scale : Native.WorkArea(new PointInt32(0, 0)).Scale;
        InitializeComponent();
        Native.Floating(this, true);
        resize.Tick += (_, _) => AnimateSize();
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
        resize.Stop();
        Close();
    }

    internal static PointCollection Plot(double[] history, double width, double height)
    {
        var points = new PointCollection();
        if (history == null) return points;
        for (int i = 0; i < history.Length; i++)
            points.Add(new Point(1 + (48 - history.Length + i) * (width - 2) / 47,
                height - 1 - Math.Clamp(history[i], 1, 33.33) / 33.33 * (height - 2)));
        return points;
    }

    internal void UpdateHud()
    {
        var c = app.Config;
        var s = app.Stats;
        double zoom = c.Scale / 100d;
        Root.RequestedTheme = app.Theme;
        if (lastDark != c.IsDark)
        {
            Native.ApplyWindowChrome(this, c.IsDark, noBorder: true);
            lastDark = c.IsDark;
        }
        void Label(TextBlock block, bool show, string text, double size = 13)
        {
            block.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            block.FontSize = size * zoom;
            block.Text = text;
        }
        FrameLine.Visibility = c.ShowApi || c.ShowFps || c.ShowFrameStats ? Visibility.Visible : Visibility.Collapsed;
        Label(Api, c.ShowApi, s?.Api ?? Lang.T("空闲", "IDLE"));
        Label(Fps, c.ShowFps, s?.Fps ?? "-- FPS", 16);
        Label(Low, c.ShowFrameStats, s?.Low ?? Lang.T("低帧 --", "1% --"));
        Label(Times, c.ShowGpuCpuMs, s?.Times ?? "GPU --   CPU --");
        var parts = new List<string>();
        if (c.ShowCpu) parts.Add(s?.Cpu ?? "CPU --");
        if (c.ShowRam) parts.Add(s?.Ram ?? Lang.T("内存 --", "RAM --"));
        if (c.ShowPower) parts.Add(s?.Battery ?? Lang.T("电池 --", "BAT --"));
        Label(SystemLine, parts.Count > 0, string.Join("    ", parts));
        Graph.Visibility = c.ShowGraph ? Visibility.Visible : Visibility.Collapsed;
        Graph.Height = 28 * zoom;
        Graph.MinWidth = 176 * zoom;

        Panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = Math.Max(84 * zoom, Panel.DesiredSize.Width + 20 * zoom);
        double height = Math.Max(34 * zoom, Panel.DesiredSize.Height + 10 * zoom);
        if (c.ShowGraph) Trace.Points = Plot(s?.History, Panel.DesiredSize.Width, Graph.Height);
        if (pointer != null && !c.Locked) return;
        if (c.Locked && pointer != null) Root.ReleasePointerCaptures();
        bool reset = c.PosX == -1 && c.PosY == -1;
        var (area, dpi) = Native.WorkArea(reset ? new PointInt32(0, 0) : new PointInt32(c.PosX, c.PosY));
        int w = (int)Math.Ceiling(width * dpi), h = (int)Math.Ceiling(height * dpi);
        int x = reset ? area.Left + (int)(12 * dpi) : c.PosX;
        int y = reset ? area.Top + (int)(12 * dpi) : c.PosY;
        var bounds = Clamp(x, y, w, h, area);
        resize.Stop();
        start = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        target = new RectInt32(bounds.X, bounds.Y, w, h);
        targetDpi = dpi;
        targetZoom = zoom;
        if (AppWindow.IsVisible && (Math.Abs(start.Width - w) > 24 || Math.Abs(start.Height - h) > 12)
            && new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            started = Environment.TickCount64;
            resize.Start();
        }
        else ApplyBounds(target);
        if (!AppWindow.IsVisible)
        {
            AppWindow.Show(false);
            previous = default;
            ApplyBounds(target);
        }
    }

    void AnimateSize()
    {
        if (!app.Config.Enabled || app.Exiting || pointer != null) { resize.Stop(); return; }
        double t = Math.Min(1, (Environment.TickCount64 - started) / 120d);
        double amount = 1 - Math.Pow(1 - t, 3);
        int Blend(int a, int b) => (int)Math.Round(a + (b - a) * amount);
        ApplyBounds(new RectInt32(Blend(start.X, target.X), Blend(start.Y, target.Y),
            Blend(start.Width, target.Width), Blend(start.Height, target.Height)));
        if (t >= 1) resize.Stop();
    }

    void ApplyBounds(RectInt32 rect)
    {
        int w = rect.Width, h = rect.Height;
        if (AppWindow.Size.Width != w || AppWindow.Size.Height != h ||
            AppWindow.Position.X != rect.X || AppWindow.Position.Y != rect.Y)
            AppWindow.MoveAndResize(rect);
        var c = app.Config;
        var style = (w, h, c.Locked, c.Opacity);
        if (style == previous) return;
        Native.HudStyle(Native.Handle(this), c.Locked, c.Opacity, w, h, Math.Min(h, (int)(12 * targetDpi * targetZoom)));
        previous = style;
    }

    static PointInt32 Clamp(int x, int y, int w, int h, Native.Rect area) =>
        new(Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - w)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - h)));

    void StartDrag(object sender, PointerRoutedEventArgs e)
    {
        if (pointer != null || app.Config.Locked || !Root.CapturePointer(e.Pointer)) return;
        pointer = e.Pointer.PointerId;
        offset = e.GetCurrentPoint(Root).Position;
        e.Handled = true;
    }

    void Drag(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != pointer || app.Config.Locked) return;
        Point p = e.GetCurrentPoint(Root).Position;
        double dpi = Root.XamlRoot.RasterizationScale;
        var pos = AppWindow.Position;
        int x = pos.X + (int)Math.Round((p.X - offset.X) * dpi);
        int y = pos.Y + (int)Math.Round((p.Y - offset.Y) * dpi);
        var area = Native.WorkArea(new PointInt32(x, y)).Area;
        AppWindow.Move(Clamp(x, y, AppWindow.Size.Width, AppWindow.Size.Height, area));
        e.Handled = true;
    }

    void EndDrag(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != pointer) return;
        pointer = null;
        Root.ReleasePointerCapture(e.Pointer);
        app.Config.PosX = AppWindow.Position.X;
        app.Config.PosY = AppWindow.Position.Y;
        app.Config.Save();
    }
}
