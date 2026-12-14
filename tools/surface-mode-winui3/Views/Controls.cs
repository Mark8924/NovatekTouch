using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using ShengFpsHud;

namespace ShengControlCenter;

// Share selection logic without rebuilding buttons under an active pointer.
internal sealed class Pills
{
    readonly ToggleButton[] buttons;
    readonly FontIcon[] checks;
    readonly TextBlock[] labels;
    int selected = -1;

    internal Pills(Grid row, string[] names, Action<int> choose, int columns = 0, bool spanFirst = false)
    {
        if (columns == 0) columns = names.Length;
        row.ColumnSpacing = row.RowSpacing = 6;
        buttons = new ToggleButton[names.Length];
        checks = new FontIcon[names.Length];
        labels = new TextBlock[names.Length];
        for (int i = 0; i < columns; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
        int slot = 0;
        for (int i = 0; i < names.Length; i++)
        {
            int span = (spanFirst && i == 0 && columns > 1) ? columns : 1;
            if (slot % columns == 0) row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int index = i;
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            checks[i] = new FontIcon { Glyph = "\uE73E", FontSize = 12, Visibility = Visibility.Collapsed };
            labels[i] = new TextBlock { Text = names[i], FontSize = 13 };
            line.Children.Add(checks[i]);
            line.Children.Add(labels[i]);
            var button = buttons[i] = new ToggleButton {
                Content = line, MinHeight = 36, CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 4, 6, 4), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, names[i]);
            button.Click += (_, _) => { Select(selected); choose(index); };
            Grid.SetColumn(button, slot % columns);
            Grid.SetRow(button, slot / columns);
            if (span > 1) Grid.SetColumnSpan(button, span);
            row.Children.Add(button);
            slot += span;
        }
    }

    internal void UpdateNames(string[] names)
    {
        for (int i = 0; i < buttons.Length && i < names.Length; i++)
        {
            labels[i].Text = names[i];
            AutomationProperties.SetName(buttons[i], names[i]);
        }
    }

    internal void Select(int index)
    {
        selected = index;
        for (int i = 0; i < buttons.Length; i++)
        {
            buttons[i].IsChecked = i == index;
            checks[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal void SetEnabled(int index, bool enabled)
    {
        if (index >= 0 && index < buttons.Length)
            buttons[index].IsEnabled = enabled;
    }
}

internal sealed class QuickSettings : IDisposable
{
    internal static string[] Outputs => Lang.IsZh
        ? new[] { "仅平板", "复制", "扩展", "仅外接" }
        : new[] { "Tablet Only", "Duplicate", "Extend", "External Only" };
    internal static string[] Tiers => Lang.IsZh
        ? new[] { "省电", "均衡", "性能" }
        : new[] { "Power Saver", "Balanced", "Performance" };
    internal static string[] Scalings => Lang.IsZh
        ? new[] { "保持比例", "拉伸铺满" }
        : new[] { "Aspect Fit", "Stretch" };
    internal static string[] SurfaceNames => Lang.IsZh
        ? new[] { "关闭", "触摸板", "数位板" }
        : new[] { "Off", "Touchpad", "Pen Tablet" };

    readonly Pills modes, rates, scaling, topology, surfaces, tiers;
    readonly TextBlock outputHint;

    internal QuickSettings(Grid display, Grid refresh, Grid scale, Grid output, Grid surface, Grid perf, bool compact, TextBlock outputHint = null)
    {
        this.outputHint = outputHint;
        var app = App.Instance;
        modes = new(display, HardwareBackend.Resolutions.Select(d => $"{d.Width}×{d.Height}").ToArray(),
            i => app.Change(_ => HardwareBackend.SetDisplay(resolution: i)),
            compact ? 2 : HardwareBackend.Resolutions.Length, spanFirst: compact);
        rates = new(refresh, HardwareBackend.Rates.Select(x => x + " Hz").ToArray(),
            i => app.Change(_ => HardwareBackend.SetDisplay(rate: i)));
        scaling = new(scale, Scalings, i => app.Change(_ => HardwareBackend.SetPanelStretchFill(i == 1)));
        topology = new(output, Outputs, i => app.Change(_ => HardwareBackend.SetDisplay(topology: i)));
        surfaces = new(surface, SurfaceNames, i => app.Change(_ => {
            HardwareBackend.SaveMode(i);
            return null;
        }));
        tiers = new(perf, Tiers, i => app.Change(_ => HardwareBackend.SetTier(i)));
        app.DeviceChanged += Update;
        app.SettingsChanged += ApplyLang;
        UpdateOutputHint();
        Update();
    }

    public void Dispose()
    {
        App.Instance.DeviceChanged -= Update;
        App.Instance.SettingsChanged -= ApplyLang;
    }

    void ApplyLang()
    {
        scaling.UpdateNames(Scalings);
        topology.UpdateNames(Outputs);
        surfaces.UpdateNames(SurfaceNames);
        tiers.UpdateNames(Tiers);
        UpdateOutputHint();
    }

    void UpdateOutputHint()
    {
        if (outputHint == null) return;
        bool hasExt = App.Instance.Device?.HasExternalDisplay ?? false;
        outputHint.Text = Lang.T("仅在插入外接显示器时可用", "Requires external display");
        outputHint.Visibility = hasExt ? Visibility.Collapsed : Visibility.Visible;
    }

    void Update()
    {
        if (App.Instance.Device is not { } d) return;
        modes.Select(Array.IndexOf(HardwareBackend.Resolutions, (Math.Max(d.Width, d.Height), Math.Min(d.Width, d.Height))));
        rates.Select(Array.IndexOf(HardwareBackend.Rates, d.Rate));
        scaling.Select(d.StretchFill ? 1 : 0);
        topology.Select(d.HasExternalDisplay ? d.TopologyIndex : 0);
        topology.SetEnabled(0, true);
        for (int i = 1; i < 4; i++) topology.SetEnabled(i, d.HasExternalDisplay);
        UpdateOutputHint();
        surfaces.Select(d.Mode);
        tiers.Select(d.Tier);
    }
}

internal sealed class HudOptions : IDisposable
{
    readonly FpsHudConfig c = App.Instance.Config;
    readonly ToggleButton[] chips;
    readonly Button resetBtn;
    readonly ToggleSwitch master;
    bool updating;

    static string[] ChipNames(bool dark) => Lang.IsZh
        ? new[] { "帧率", "低帧", "帧时间曲线", "图形接口", "GPU/CPU", "CPU", "内存", "功耗", "锁定穿透", dark ? "深色" : "浅色" }
        : new[] { "FPS", "1% Low", "Graph", "API", "GPU/CPU", "CPU", "RAM", "Power", "Click-Through", dark ? "Dark" : "Light" };

    internal HudOptions(ToggleSwitch enabled, Grid grid, bool compact)
    {
        master = enabled;
        string[] names = ChipNames(c.IsDark);
        Action<bool>[] set = [v => c.ShowFps = v, v => c.ShowFrameStats = v, v => c.ShowGraph = v,
            v => c.ShowApi = v, v => c.ShowGpuCpuMs = v, v => c.ShowCpu = v, v => c.ShowRam = v,
            v => c.ShowPower = v, v => c.Locked = v, v => c.IsDark = v];
        chips = new ToggleButton[names.Length];
        int columns = compact ? 3 : 4;
        grid.RowSpacing = grid.ColumnSpacing = 6;
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i <= names.Length; i++)
        {
            int index = i;
            if (i % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            ButtonBase b;
            if (i == names.Length)
            {
                resetBtn = new Button { Content = Lang.T("重置位置", "Reset Position") };
                resetBtn.Click += (_, _) => { c.PosX = c.PosY = -1; App.Instance.ApplySettings(); };
                Grid.SetColumnSpan(resetBtn, columns - i % columns);
                b = resetBtn;
            }
            else
            {
                var chip = chips[i] = new ToggleButton { Content = names[i] };
                chip.Click += (_, _) =>
                {
                    set[index](chip.IsChecked == true);
                    if (!(c.ShowFps || c.ShowFrameStats || c.ShowGraph || c.ShowApi ||
                        c.ShowGpuCpuMs || c.ShowCpu || c.ShowRam || c.ShowPower)) c.ShowFps = true;
                    App.Instance.ApplySettings(index == 9);
                };
                b = chip;
            }
            b.MinHeight = 36;
            b.FontSize = 13;
            b.CornerRadius = new CornerRadius(4);
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.Padding = new Thickness(6, 3, 6, 3);
            Grid.SetRow(b, i / columns);
            Grid.SetColumn(b, i % columns);
            grid.Children.Add(b);
        }
        master.Toggled += (_, _) =>
        {
            if (updating) return;
            c.Enabled = master.IsOn;
            App.Instance.ApplySettings();
        };
        App.Instance.SettingsChanged += Update;
        Update();
    }

    public void Dispose() => App.Instance.SettingsChanged -= Update;

    void Update()
    {
        updating = true;
        master.IsOn = c.Enabled;
        string[] names = ChipNames(c.IsDark);
        bool[] values = [c.ShowFps, c.ShowFrameStats, c.ShowGraph, c.ShowApi, c.ShowGpuCpuMs,
            c.ShowCpu, c.ShowRam, c.ShowPower, c.Locked, c.IsDark];
        for (int i = 0; i < values.Length; i++)
        {
            chips[i].IsChecked = values[i];
            chips[i].Content = names[i];
        }
        resetBtn.Content = Lang.T("重置位置", "Reset Position");
        updating = false;
    }
}
