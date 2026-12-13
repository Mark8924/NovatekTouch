using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ShengControlCenter;

public sealed partial class FpsHudPage : Page
{
    readonly App app = App.Instance;

    public FpsHudPage()
    {
        InitializeComponent();
        new HudOptions(Master, Metrics, false);
        Alpha.Value = app.Config.Opacity;
        Zoom.Value = app.Config.Scale;
        ApplyLang();
        Alpha.ValueChanged += (_, _) => Save();
        Zoom.ValueChanged += (_, _) => Save();
        app.StatsChanged += Preview;
        app.SettingsChanged += OnSettingsChanged;
        Loaded += (_, _) => Preview();
    }

    void OnSettingsChanged()
    {
        ApplyLang();
        Preview();
    }

    void ApplyLang()
    {
        PageTitle.Text = Lang.T("性能浮窗", "FPS HUD");
        ShowHudSection.Text = Lang.T("显示浮窗", "Show Overlay");
        AutomationProperties.SetName(Master, ShowHudSection.Text);
        PreviewSection.Text = Lang.T("预览", "Preview");
        Labels();
    }

    void Labels()
    {
        Alpha.Header = Lang.T($"不透明度   {Alpha.Value:0}%", $"Opacity   {Alpha.Value:0}%");
        Zoom.Header = Lang.T($"大小   {Zoom.Value:0}%", $"Scale   {Zoom.Value:0}%");
    }

    void Save()
    {
        Labels();
        app.Config.Opacity = (int)Alpha.Value;
        app.Config.Scale = (int)Zoom.Value;
        app.ApplySettings();
    }

    void Preview()
    {
        if (!IsLoaded || app.Stats is not { } s) return;
        var c = app.Config;
        Frames.Text = string.Join("    ", new[] { c.ShowApi ? s.Api : "", c.ShowFps ? s.Fps : "",
            c.ShowFrameStats ? s.Low : "" }).Trim();
        Frames.Visibility = Frames.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SystemStats.Text = string.Join("    ", new[] { c.ShowGpuCpuMs ? s.Times : "", c.ShowCpu ? s.Cpu : "",
            c.ShowRam ? s.Ram : "", c.ShowPower ? s.Battery : "" }).Trim();
        Graph.Visibility = c.ShowGraph ? Visibility.Visible : Visibility.Collapsed;
        if (c.ShowGraph && Graph.ActualWidth > 2) Trace.Points = FpsHudWindow.Plot(s.History, Graph.ActualWidth, Graph.Height);
    }
}
