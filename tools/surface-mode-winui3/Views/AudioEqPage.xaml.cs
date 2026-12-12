using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ShengAudioEq;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.UI;
using Path = System.IO.Path;

namespace ShengControlCenter;

public sealed partial class AudioEqPage : Page
{
    static readonly int[] Centers = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    static readonly uint[] PresetIds = [5, 3, 6, 1, 255, 2, 0, 4, 255];
    readonly List<EqProfile> saved = EqEngine.LoadCustomPresets();
    readonly Slider[] sliders = new Slider[10];
    readonly TextBlock[] values = new TextBlock[10];
    readonly Pills presets;
    readonly DispatcherTimer commit = new() { Interval = TimeSpan.FromMilliseconds(180) };
    readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(400) };
    EqProfile profile;
    bool updating, pending;
    double volume = -16;
    long lastWrite;
    uint? pointer;
    EqBand Selected => profile.Bands[Math.Max(0, Slot.SelectedIndex)];

    public AudioEqPage()
    {
        InitializeComponent();
        if (!EqEngine.TryGetFromDriver(out profile, out string error))
        {
            profile = EqEngine.BuildPreset(0);
            error ??= "无法读取驱动配置，当前为离线预览";
        }
        Status.Text = error ?? "已连接 QcomAudio";
        presets = new(Presets, ["原声直通", "影院", "音乐", "人声", "澎湃低音", "游戏", "均衡", "柔和", "自定义"], Pick, 3);
        BuildBands();
        Slot.ItemsSource = Enumerable.Range(1, 10).Select(i => $"第 {i} 段").ToArray();
        Slot.SelectedIndex = 0;
        Filter.ItemsSource = new[] { "直通", "峰值", "低架", "高架", "高通", "低通" };
        Slot.SelectionChanged += (_, _) => { if (!updating) Render(); };
        Filter.SelectionChanged += (_, _) => Change(() => Selected.Type = (EqFilterType)Filter.SelectedIndex);
        BandEnabled.Toggled += (_, _) => Change(() => Selected.Enabled = BandEnabled.IsOn);
        Frequency.ValueChanged += (_, e) => { if (double.IsFinite(e.NewValue)) Change(() => Selected.FreqHz = e.NewValue); };
        Quality.ValueChanged += (_, e) => { if (double.IsFinite(e.NewValue)) Change(() => Selected.Q = e.NewValue); };
        Gain.ValueChanged += (_, e) => { if (double.IsFinite(e.NewValue)) Change(() => Selected.GainDb = e.NewValue); };
        Bypass.Toggled += (_, _) =>
        {
            if (updating) return;
            Flush();
            profile.Active = !Bypass.IsOn;
            if (profile.Active && profile.PresetId == 5) profile.PresetId = 255;
            Render();
            Write(false);
        };
        Loud.Toggled += (_, _) => Change(() => profile.LoudnessEnabled = Loud.IsOn);
        Bass.Toggled += (_, _) => Change(() => profile.VbassEnabled = Bass.IsOn);
        Wide.Toggled += (_, _) => Change(() => profile.WideEnabled = Wide.IsOn);
        Limiter.Toggled += (_, _) => Change(() => profile.SoftLimiter = Limiter.IsOn);
        AutoGain.Toggled += (_, _) => Change(() => profile.AutoPreGain = AutoGain.IsOn);
        LoudLevel.ValueChanged += (_, _) => Change(() => profile.LoudnessLevel = (int)LoudLevel.Value);
        BassLevel.ValueChanged += (_, _) => Change(() => profile.VbassLevel = (int)BassLevel.Value);
        WideLevel.ValueChanged += (_, _) => Change(() => profile.WideLevel = (int)WideLevel.Value);
        Trim.ValueChanged += (_, _) => Change(() => profile.TweeterTrimDb = (int)Trim.Value);
        PreGain.ValueChanged += (_, _) => Change(() => profile.ManualPreGainDb = PreGain.Value);
        Curve.SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
        Saved.SelectionChanged += (_, _) =>
        {
            if (!updating && Saved.SelectedIndex >= 0) Apply(saved[Saved.SelectedIndex].Clone());
        };
        ReloadSaved();
        commit.Tick += (_, _) => Flush();
        poll.Tick += (_, _) => Poll();
        Loaded += (_, _) => { Poll(); poll.Start(); };
        Unloaded += (_, _) => { poll.Stop(); Flush(); };
        Render();
    }

    void BuildBands()
    {
        string[] labels = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        for (int i = 0; i < 10; i++)
        {
            int index = i;
            Bands.ColumnDefinitions.Add(new ColumnDefinition());
            var stack = new StackPanel { Spacing = 4 };
            values[i] = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, FontSize = 12 };
            var slider = sliders[i] = new Slider { Orientation = Orientation.Vertical,
                Minimum = -15, Maximum = 15, StepFrequency = 0.1, Height = 144, MinWidth = 40,
                HorizontalAlignment = HorizontalAlignment.Center };
            AutomationProperties.SetName(slider, $"{Centers[i]} Hz 增益");
            slider.ValueChanged += (_, e) => SetBand(index, e.NewValue);
            stack.Children.Add(values[i]);
            stack.Children.Add(slider);
            stack.Children.Add(new TextBlock { Text = labels[i], HorizontalAlignment = HorizontalAlignment.Center });
            Grid.SetColumn(stack, i);
            Bands.Children.Add(stack);
        }
    }

    void Poll()
    {
        if (!App.Instance.MainVisible) return;
        bool ok = EqEngine.TryGetLiveVolumeDb(out double v);
        Volume.Text = "主音量   " + (!ok ? "--" : v <= -60 ? "静音" : $"{v:0.0} dB");
        if (ok && Math.Abs(v - volume) >= 0.15) { volume = v; Draw(); }
    }

    void Pick(int i)
    {
        if (i == 8) { Change(MakeGraphic); return; }
        var p = EqEngine.BuildPreset(i == 4 ? 3 : PresetIds[i]);
        if (i == 4)
        {
            // A user-space variation of cinema, never redefine a driver preset ID.
            p.PresetId = 255;
            p.VbassLevel = 10;
            p.Name = "澎湃低音";
        }
        Apply(p);
    }

    void Apply(EqProfile p)
    {
        pending = false;
        commit.Stop();
        profile = p;
        if (!p.Name.Equals(Saved.SelectedItem as string, StringComparison.OrdinalIgnoreCase))
            Saved.SelectedIndex = -1;
        Render();
        Write(true);
    }

    void Reset(object sender, RoutedEventArgs e) => Apply(EqEngine.BuildPreset(0));

    bool Graphic => profile.Bands.Select((b, i) => b.Type == EqFilterType.Peaking &&
        b.Enabled && b.FreqHz == Centers[i]).All(x => x);

    double BandGain(int index) => Graphic ? profile.Bands[index].GainDb :
        Math.Round(Math.Clamp(EqEngine.EvalProfileDb(profile, Centers[index], false), -15, 15), 1);

    void MakeGraphic()
    {
        if (Graphic) return;
        // Sample the parametric response before replacing any of its filters.
        profile.Bands = Centers.Select((hz, i) => new EqBand(EqFilterType.Peaking, true, hz, BandGain(i), 1.4)).ToArray();
    }

    void SetBand(int index, double gain) => Change(() =>
    {
        MakeGraphic();
        profile.Bands[index].GainDb = Math.Round(gain, 1);
        Slot.SelectedIndex = index;
    });

    void Change(Action edit)
    {
        if (updating) return;
        updating = true;
        edit();
        profile.Active = true;
        profile.PresetId = 255;
        profile.Name = "自定义";
        Saved.SelectedIndex = -1;
        Render();
        if (Environment.TickCount64 - lastWrite >= 25) Write(false);
        pending = true;
        commit.Stop();
        commit.Start();
    }

    internal void Flush()
    {
        commit.Stop();
        if (pending) Write(true);
        pending = false;
    }

    void Write(bool persist)
    {
        lastWrite = Environment.TickCount64;
        Status.Text = EqEngine.TrySetToDriver(profile, persist, out string error)
            ? persist ? "已应用并保存" : "已实时应用" : error;
    }

    void Render()
    {
        updating = true;
        var p = profile;
        presets.Select(!p.Active ? 0 : p.PresetId == 255 ? p.Name == "澎湃低音" ? 4 : 8 :
            Array.IndexOf(PresetIds, p.PresetId));
        Bypass.IsOn = !p.Active;
        Loud.IsOn = LoudLevel.IsEnabled = p.LoudnessEnabled;
        Bass.IsOn = BassLevel.IsEnabled = p.VbassEnabled;
        Wide.IsOn = WideLevel.IsEnabled = p.WideEnabled;
        LoudLevel.Value = p.LoudnessLevel;
        BassLevel.Value = p.VbassLevel;
        WideLevel.Value = p.WideLevel;
        Limiter.IsOn = p.SoftLimiter;
        AutoGain.IsOn = p.AutoPreGain;
        Trim.Value = p.TweeterTrimDb;
        TrimLabel.Text = $"高音单元衰减   {p.TweeterTrimDb} dB";
        PreGain.IsEnabled = !p.AutoPreGain;
        PreGain.Value = EqEngine.ComputeEffectivePreGainDb(p);
        GainLabel.Text = $"前级增益   {PreGain.Value:0.0} dB";
        Filter.SelectedIndex = (int)Selected.Type;
        BandEnabled.IsOn = Selected.Enabled;
        Frequency.Value = Selected.FreqHz;
        Gain.IsEnabled = Selected.Type is not (EqFilterType.HighPass or EqFilterType.LowPass);
        Gain.Value = Selected.GainDb;
        Quality.Value = Selected.Q;
        for (int i = 0; i < 10; i++)
        {
            sliders[i].Value = BandGain(i);
            values[i].Text = sliders[i].Value.ToString("+0.0;-0.0;0.0");
        }
        Description.Text = Graphic ? (p.LoudnessEnabled && p.Active ? "十段均衡器    曲线包含实时等响补偿" : "十段均衡器") :
            "滑块显示各频点的静态响应，调整时将转换为十段自定义均衡。可在下方直接编辑原始滤波器。";
        updating = false;
        Draw();
    }

    void BeginEdit(object sender, PointerRoutedEventArgs e)
    {
        if (pointer != null || !Curve.CapturePointer(e.Pointer)) return;
        pointer = e.Pointer.PointerId;
        Edit(sender, e);
    }

    void Edit(object sender, PointerRoutedEventArgs e)
    {
        if (pointer != e.Pointer.PointerId || Curve.ActualWidth <= 0) return;
        var pt = e.GetCurrentPoint(Curve).Position;
        int index = Math.Clamp((int)(pt.X * 10 / Curve.ActualWidth), 0, 9);
        SetBand(index, Math.Clamp(15 - pt.Y * 30 / Curve.Height, -15, 15));
        e.Handled = true;
    }

    void FinishEdit(object sender, PointerRoutedEventArgs e)
    {
        if (pointer != e.Pointer.PointerId) return;
        pointer = null;
        Curve.ReleasePointerCapture(e.Pointer);
        Flush();
    }

    void Draw()
    {
        double w = Curve.ActualWidth, h = Curve.Height;
        if (w < 1 || profile == null) return;
        Curve.Children.Clear();
        var accent = ActualTheme == ElementTheme.Light ? Color.FromArgb(255, 0, 102, 178) : Color.FromArgb(255, 92, 204, 255);
        var brush = new SolidColorBrush(accent);
        for (int i = 0; i <= 10; i++)
        {
            double x = w * (i + 0.5) / 10, y = h * i / 10;
            Curve.Children.Add(new Line { X2 = w, Y1 = y, Y2 = y, Stroke = brush, Opacity = i == 5 ? .38 : .11 });
            if (i < 10) Curve.Children.Add(new Line { X1 = x, X2 = x, Y2 = h, Stroke = brush, Opacity = .09 });
        }
        var area = new Polygon { Points = new PointCollection() };
        var line = new Polyline { Points = new PointCollection(), Stroke = brush, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
        for (int i = 0; i <= 256; i++)
        {
            double t = i / 256d, hz = Math.Clamp(31.25 * Math.Pow(2, t * 10 - .5), 20, 20000);
            double db = EqEngine.EvalProfileDb(profile, hz, false) + EqEngine.EvalLoudnessDeltaDb(profile, hz, volume);
            var point = new Point(w * t, h * (15 - Math.Clamp(db, -15, 15)) / 30);
            area.Points.Add(point);
            line.Points.Add(point);
        }
        area.Points.Add(new Point(w, h));
        area.Points.Add(new Point(0, h));
        var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fill.GradientStops.Add(new GradientStop { Color = accent, Offset = 0 });
        fill.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, accent.R, accent.G, accent.B), Offset = 1 });
        area.Opacity = .32;
        area.Fill = fill;
        Curve.Children.Add(area);
        Curve.Children.Add(line);
    }

    void ReloadSaved()
    {
        updating = true;
        Saved.ItemsSource = saved.Select(x => x.Name).ToArray();
        Saved.SelectedIndex = -1;
        updating = false;
    }

    async void SavePreset(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { Text = $"我的调音 {saved.Count + 1}", MaxLength = 64 };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            Title = "保存预设", Content = input, PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string name = input.Text.Trim().Replace('|', '-');
        if (name.Length == 0) return;
        var copy = profile.Clone();
        copy.PresetId = 255;
        copy.Name = name;
        int index = saved.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) { index = saved.Count; saved.Add(copy); }
        else saved[index] = copy;
        EqEngine.SaveCustomPresets(saved);
        ReloadSaved();
        Saved.SelectedIndex = index;
    }

    void DeletePreset(object sender, RoutedEventArgs e)
    {
        if (Saved.SelectedIndex < 0) return;
        saved.RemoveAt(Saved.SelectedIndex);
        EqEngine.SaveCustomPresets(saved);
        ReloadSaved();
    }

    async void Import(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Instance.MainHandle);
            picker.FileTypeFilter.Add(".txt");
            var file = await picker.PickSingleFileAsync();
            if (file != null) Apply(EqEngine.ImportEqualizerApo(await File.ReadAllTextAsync(file.Path),
                Path.GetFileNameWithoutExtension(file.Name)));
        }
        catch (Exception ex) { Status.Text = "导入失败 " + ex.Message; }
    }

    async void Export(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "Sheng_Speaker_EQ" };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Instance.MainHandle);
            picker.FileTypeChoices.Add("Equalizer APO", new List<string> { ".txt" });
            var file = await picker.PickSaveFileAsync();
            if (file != null) await File.WriteAllTextAsync(file.Path, EqEngine.ExportEqualizerApo(profile), Encoding.UTF8);
        }
        catch (Exception ex) { Status.Text = "导出失败 " + ex.Message; }
    }
}
