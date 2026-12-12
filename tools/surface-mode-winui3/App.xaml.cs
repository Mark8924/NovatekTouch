using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using ShengFpsHud;

namespace ShengControlCenter;

public partial class App : Application
{
    internal static App Instance => (App)Current;
    internal readonly FpsHudConfig Config = FpsHudConfig.Load();
    readonly HardwareBackend hardware = new();
    readonly SemaphoreSlim queue = new(1);
    readonly TelemetryBackend telemetry = new();
    readonly string settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WinSheng", "ui_settings.ini");
    readonly int initialRequest;
    TrayIconService tray;
    TrayFlyoutWindow flyout;
    FpsHudWindow overlay;
    MainWindow main;
    DispatcherTimer sampling, syncing;
    bool samplingNow;
    internal bool Exiting { get; private set; }
    internal HardwareBackend.State Device { get; private set; }
    internal TelemetryBackend.Reading Stats { get; private set; }
    internal event Action DeviceChanged, StatsChanged, SettingsChanged;
    internal string HardwareError { get; private set; }
    internal bool MainVisible => main.AppWindow.IsVisible;
    internal nint MainHandle => Native.Handle(main);
    internal ElementTheme Theme => Config.IsDark ? ElementTheme.Dark : ElementTheme.Light;

    internal App(int request)
    {
        initialRequest = request;
        InitializeComponent();
        Config.IsDark = false;
        try { Config.IsDark = File.ReadAllText(settings).Trim().Equals("Theme=Dark", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        main = new MainWindow();
        tray = new TrayIconService(Launch, Refresh, ExitApp);
        sampling = Timer(400, Sample);
        syncing = Timer(3000, Refresh);
        Launch(initialRequest);
        Refresh();
        Sample();
    }

    internal static DispatcherTimer Timer(int ms, Action action)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => action();
        timer.Start();
        return timer;
    }

    void Launch(int flags)
    {
        if (Exiting) return;
        if ((flags & Program.Hud) != 0) Config.Enabled = true;
        bool theme = (flags & (Program.Light | Program.Dark)) != 0;
        if (theme) Config.IsDark = (flags & Program.Dark) != 0;
        ApplySettings(theme);
        int page = flags & 7;
        if (page is >= 1 and <= 4) Open(page - 1);
        if ((flags & Program.Flyout) != 0)
        {
            flyout ??= new TrayFlyoutWindow();
            flyout.ShowPanel();
            Refresh();
        }
    }

    internal void Open(int page)
    {
        flyout?.AppWindow.Hide();
        main.ShowPage(page);
    }

    internal void ToggleTheme()
    {
        Config.IsDark = !Config.IsDark;
        ApplySettings(true);
    }

    internal void ApplySettings(bool saveTheme = false)
    {
        if (saveTheme)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settings));
                File.WriteAllText(settings, "Theme=" + Theme);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HardwareError = "无法保存主题 " + ex.Message;
                DeviceChanged?.Invoke();
            }
        }
        Config.Save();
        SettingsChanged?.Invoke();
        if (Config.Enabled)
        {
            overlay ??= new FpsHudWindow();
            overlay.UpdateHud();
        }
        else overlay?.AppWindow.Hide();
    }

    async void Sample()
    {
        if (samplingNow || Exiting) return;
        samplingNow = true;
        try
        {
            bool capture = Config.Enabled || (main.AppWindow.IsVisible && main.CurrentPage == 3);
            Stats = await Task.Run(() => telemetry.Sample(capture));
            if (Exiting) return;
            StatsChanged?.Invoke();
            if (Config.Enabled) overlay?.UpdateHud();
        }
        finally { samplingNow = false; }
    }

    internal void Refresh() => Change(null);

    internal async void Change(Func<HardwareBackend, string> action)
    {
        if (Exiting || (action == null && queue.CurrentCount == 0)) return;
        await queue.WaitAsync();
        try
        {
            if (Exiting) return;
            var result = await Task.Run(() => (Error: action?.Invoke(hardware), Device: hardware.Sync()));
            Device = result.Device;
            if (action != null) HardwareError = result.Error;
        }
        catch (Exception ex) { HardwareError = ex.Message; }
        finally { queue.Release(); }
        if (!Exiting) DeviceChanged?.Invoke();
    }

    internal void ExitApp()
    {
        if (Exiting) return;
        Exiting = true;
        sampling.Stop();
        syncing.Stop();
        telemetry.Stop();
        tray.Dispose();
        main.Flush();
        overlay?.Close();
        flyout?.Close();
        main.Close();
        Exit();
    }
}
