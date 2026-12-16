using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ShengControlCenter;

public sealed partial class HomePage : Page
{
    readonly App app = App.Instance;
    readonly Pills area, light, posture, ogl;
    bool updating;

    static string[] PostureLabels => Lang.IsZh
        ? new[] { "跟随键盘", "锁定桌面", "锁定平板" }
        : new[] { "Auto", "Desktop", "Tablet" };

    public HomePage()
    {
        InitializeComponent();
        new QuickSettings(Resolution, RefreshRate, Scaling, Output, Surface, Performance, false, OutputHint);
        area = new(Area, HardwareBackend.AreaPresets.Select(p => p + "%").ToArray(), i =>
            app.Change(_ => { HardwareBackend.SaveAreaPct(HardwareBackend.AreaPresets[i]); return null; }));
        light = new(Backlight, HardwareBackend.BacklightPresets.Select(p => p + "%").ToArray(),
            i => SetLight(HardwareBackend.BacklightPresets[i]));
        posture = new(Posture, PostureLabels, i => app.Change(h => h.SetPosture(i)));
        ogl = new(OglEngine, new[] { "Zink", "Freedreno" }, i => _ = app.SwitchOpenGlEngine(i == 1));
        foreach (var box in new[] { Middle, Lower })
        {
            box.SelectionChanged += (_, _) =>
            {
                if (!updating && box.SelectedIndex >= 0)
                {
                    bool isMid = box == Middle;
                    int idx = box.SelectedIndex;
                    app.Change(_ => { HardwareBackend.SetPen(isMid, idx); return null; });
                }
            };
        }
        HighResponse.Toggled += (_, _) =>
        {
            if (updating) return;
            bool on = HighResponse.IsOn;
            app.Change(_ => { HardwareBackend.SaveTouchHighResp(on); return null; });
        };
        TouchpadSmooth.Toggled += (_, _) =>
        {
            if (updating) return;
            bool on = TouchpadSmooth.IsOn;
            app.Change(h => h.SetTouchpadSmooth(on));
        };
        app.DeviceChanged += Update;
        app.StatsChanged += ReadStats;
        app.SettingsChanged += ApplyLang;
        ApplyLang();
        Update();
        ReadStats();
    }

    void ApplyLang()
    {
        updating = true;
        PageTitle.Text = Lang.T("设备概览", "Overview");
        DisplaySection.Text = Lang.T("显示", "Display");
        ScalingHeader.Text = Lang.T("画面填充", "Scaling");
        OutputHeader.Text = Lang.T("外接显示器", "External Display");
        PerfSection.Text = Lang.T("性能", "Performance");
        TouchSection.Text = Lang.T("触控与手写笔", "Touch & Pen");
        HighResponse.OnContent = HighResponse.OffContent = Lang.T("触控高响应", "High-Response Touch");
        PenAreaHeader.Text = Lang.T("有效区域", "Active Area");
        Middle.Header = Lang.T("上侧键", "Upper Button");
        Lower.Header = Lang.T("下侧键", "Lower Button");
        int midIdx = app.Device?.Middle ?? Middle.SelectedIndex;
        int lowIdx = app.Device?.Lower ?? Lower.SelectedIndex;
        var penLabels = Enumerable.Range(0, 4).Select(HardwareBackend.PenActionLabel).ToArray();
        Middle.ItemsSource = penLabels;
        Lower.ItemsSource = penLabels;
        if (midIdx >= 0) Middle.SelectedIndex = midIdx;
        if (lowIdx >= 0) Lower.SelectedIndex = lowIdx;
        PairBtn.Content = Lang.T("配对触控笔", "Pair Pen");
        PenSettingsBtn.Content = Lang.T("笔设置", "Pen Settings");
        KeyboardSection.Text = Lang.T("键盘与形态", "Keyboard & Posture");
        DimBtn.Content = Lang.T("调暗 10%", "-10%");
        BrightenBtn.Content = Lang.T("调亮 10%", "+10%");
        PostureBtn.Content = Lang.T("切换形态", "Toggle Posture");
        RepairBtn.Content = Lang.T("修复图标间距", "Fix Icon Spacing");
        posture.UpdateNames(PostureLabels);
        TouchpadSmooth.OnContent = TouchpadSmooth.OffContent = Lang.T("触控板 288 Hz 平滑增强", "Touchpad 288 Hz Smoothing");
        TouchpadSmoothHint.Text = Lang.T(
            "默认关闭（原厂原生触控板）。开启后启用 288 Hz 插值平滑，切换时键盘会短暂重连。",
            "Off by default (native touchpad). Enables 288 Hz interpolation smoothing and briefly reconnects the keyboard when toggled.");
        OglSection.Text = Lang.T("OpenGL 引擎", "OpenGL Engine");
        updating = false;
    }

    void ReadStats()
    {
        if (app.Stats is { } s) LiveStats.Text = $"{s.Cpu}      {s.Ram}      {s.Battery}";
    }

    void Update()
    {
        ErrorText.Text = app.HardwareError ?? "";
        ErrorText.Visibility = ErrorText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (app.Device is not { } d) return;
        updating = true;
        area.Select(Array.IndexOf(HardwareBackend.AreaPresets, d.Area));
        Middle.SelectedIndex = d.Middle;
        Lower.SelectedIndex = d.Lower;
        HighResponse.IsOn = d.HighResponse;
        light.Select(Array.IndexOf(HardwareBackend.BacklightPresets, d.Backlight));
        posture.Select(d.Posture);
        TouchpadSmooth.IsOn = d.TouchpadSmooth;
        bool oglFound = !string.IsNullOrEmpty(d.Graphics.AdapterKeyPath);
        ogl.Select(oglFound ? (d.Graphics.IsNativeFreedrenoActive ? 1 : 0) : -1);
        ogl.SetEnabled(0, oglFound && !app.OglBusy);
        ogl.SetEnabled(1, oglFound && d.Graphics.HasNativeFreedreno64 && !app.OglBusy);
        OglEngine.Opacity = app.OglBusy ? 0.6 : 1.0;
        updating = false;
    }

    void SetLight(int value) => app.Change(h => { h.SetBacklight(Math.Clamp(value, 0, 100)); return null; });
    int Brightness => app.Device is { Backlight: >= 0 } d ? d.Backlight : 40;
    void Brighten(object sender, RoutedEventArgs e) => SetLight(Brightness + 10);
    void Dim(object sender, RoutedEventArgs e) => SetLight(Brightness - 10);
    void TogglePosture(object sender, RoutedEventArgs e) => app.Change(h => h.SetPosture(HardwareBackend.ToggleTarget()));
    void Repair(object sender, RoutedEventArgs e) => app.Change(_ => { HardwareBackend.FixDesktopIconSpacing(true); return null; });
    void Pair(object sender, RoutedEventArgs e) => app.Change(_ => HardwareBackend.LaunchFocusPenPairing());
    async void PenSettings(object sender, RoutedEventArgs e) => await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:pen"));
}
