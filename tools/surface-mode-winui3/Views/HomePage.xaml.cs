using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ShengControlCenter;

public sealed partial class HomePage : Page
{
    readonly App app = App.Instance;
    readonly Pills area, light, posture;
    bool updating;

    public HomePage()
    {
        InitializeComponent();
        new QuickSettings(Resolution, RefreshRate, Scaling, Output, Surface, Performance, false);
        area = new(Area, HardwareBackend.AreaPresets.Select(p => p + "%").ToArray(), i =>
            app.Change(_ => { HardwareBackend.SaveAreaPct(HardwareBackend.AreaPresets[i]); return null; }));
        light = new(Backlight, HardwareBackend.BacklightPresets.Select(p => p + "%").ToArray(),
            i => SetLight(HardwareBackend.BacklightPresets[i]));
        posture = new(Posture, ["跟随键盘", "锁定桌面", "锁定平板"], i => app.Change(h => h.SetPosture(i)));
        foreach (var box in new[] { Middle, Lower })
        {
            box.ItemsSource = Enumerable.Range(0, 4).Select(HardwareBackend.PenActionLabel).ToArray();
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
        app.DeviceChanged += Update;
        app.StatsChanged += ReadStats;
        Update();
        ReadStats();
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
        string output = d.TopologyIndex < 0 ? "未知" : QuickSettings.Outputs[d.TopologyIndex];
        string scale = d.StretchFill ? "拉伸铺满" : "保持比例";
        DisplayInfo.Text = $"主屏 {d.Width} × {d.Height}    {d.Rate} Hz    {scale}    {output}";
        PerfInfo.Text = d.PerfOnline ? "大核频率上限   " + new[] { "2.34 GHz", "2.73 GHz", "3.19 GHz" }[d.Tier]
            : "等待 SM8550Perf 驱动，当前显示保存的设置";
        SurfaceInfo.Text = d.Surface + "    以下设置仅在使用外接屏时生效";
        bool penBlockedBy144 = d.Rate > 120 && d.TopologyIndex != 3;
        PenRateHint.Text = "当前 144 Hz 下硬件不支持主动笔书写，使用手写笔请先切换至 120 Hz 或 60 Hz";
        PenRateHint.Visibility = penBlockedBy144 ? Visibility.Visible : Visibility.Collapsed;
        PenArea.Text = $"数位板有效区域   {d.Area}%";
        area.Select(Array.IndexOf(HardwareBackend.AreaPresets, d.Area));
        Middle.SelectedIndex = d.Middle;
        Lower.SelectedIndex = d.Lower;
        HighResponse.IsOn = d.HighResponse;
        KeyboardInfo.Text = d.PostureName + (d.Attached ? "    键盘已连接" : "    键盘未连接") +
            (d.Backlight >= 0 ? $"    背光 {d.Backlight}%" : "");
        light.Select(Array.IndexOf(HardwareBackend.BacklightPresets, d.Backlight));
        posture.Select(d.Posture);
        Engine.Text = string.IsNullOrEmpty(d.Graphics.CurrentOgl64) ? "未检测到 Adreno 驱动" :
            (d.Graphics.IsNativeFreedrenoActive ? "原生 Freedreno    " : "Zink 转译    ") + d.Graphics.EffectiveOgl64;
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
    void Graphics(object sender, RoutedEventArgs e) => app.Open(2);
}
