using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using ShengFpsHud;
using ShengGraphicsCompat;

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
    DispatcherTimer sampling, syncing, reopenFlyout;
    bool samplingNow, reopenFlyoutPending;
    internal bool Exiting { get; private set; }
    internal HardwareBackend.State Device { get; private set; }
    internal TelemetryBackend.Reading Stats { get; private set; }
    internal event Action DeviceChanged, StatsChanged, SettingsChanged;
    internal string HardwareError { get; private set; }
    internal bool OglBusy { get; private set; }
    internal bool MainVisible => main.AppWindow.IsVisible;
    internal nint MainHandle => Native.Handle(main);
    internal ElementTheme Theme => Config.IsDark ? ElementTheme.Dark : ElementTheme.Light;

    internal App(int request)
    {
        initialRequest = request;
        InitializeComponent();
        Config.IsDark = false;
        Lang.SetZh(Lang.DetectSystemZh());
        try
        {
            foreach (string raw in File.ReadAllLines(settings))
            {
                string line = raw.Trim();
                if (line.Equals("Theme=Dark", StringComparison.OrdinalIgnoreCase)) Config.IsDark = true;
                else if (line.Equals("Theme=Light", StringComparison.OrdinalIgnoreCase)) Config.IsDark = false;
                else if (line.Equals("Lang=zh", StringComparison.OrdinalIgnoreCase)) Lang.SetZh(true);
                else if (line.Equals("Lang=en", StringComparison.OrdinalIgnoreCase)) Lang.SetZh(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        main = new MainWindow();
        tray = new TrayIconService(Launch, ToggleFlyout, Refresh, OnDisplayChanged, ExitApp);
        sampling = Timer(400, Sample);
        syncing = Timer(3000, Refresh);
        reopenFlyout = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        reopenFlyout.Tick += (_, _) =>
        {
            reopenFlyout.Stop();
            if (!reopenFlyoutPending || Exiting) return;
            reopenFlyoutPending = false;
            ShowFlyout();
        };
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

    void ToggleFlyout()
    {
        if (Exiting) return;
        reopenFlyoutPending = false;
        reopenFlyout?.Stop();
        if (flyout != null)
        {
            if (flyout.AppWindow.IsVisible)
            {
                flyout.AppWindow.Hide();
                return;
            }
            if (Environment.TickCount64 - flyout.LastDeactivatedTick < 220)
                return;
        }
        ShowFlyout();
    }

    void ShowFlyout()
    {
        if (Exiting) return;
        var (_, scale) = Native.WorkArea();
        if (flyout != null && flyout.NeedsRecreate(scale))
        {
            flyout.DisposeWindow();
            flyout = null;
        }
        flyout ??= new TrayFlyoutWindow(scale);
        flyout.ShowPanel();
        Refresh();
    }

    void OnDisplayChanged()
    {
        if (Exiting) return;
        Refresh();
        bool wasVisible = flyout != null && flyout.AppWindow.IsVisible;
        if (flyout != null)
        {
            flyout.DisposeWindow();
            flyout = null;
        }
        if (wasVisible || reopenFlyoutPending)
        {
            reopenFlyoutPending = true;
            reopenFlyout?.Stop();
            reopenFlyout?.Start();
        }
        if (overlay != null)
        {
            var scale = Native.WorkArea(Config.PosX == -1 && Config.PosY == -1
                ? new Windows.Graphics.PointInt32(0, 0)
                : new Windows.Graphics.PointInt32(Config.PosX, Config.PosY)).Scale;
            if (overlay.NeedsRecreate(scale))
            {
                overlay.DisposeWindow();
                overlay = null;
                if (Config.Enabled) EnsureOverlay();
            }
            else if (Config.Enabled)
            {
                overlay.UpdateHud();
            }
        }
        if (main != null && main.AppWindow.IsVisible)
            main.EnsureInWorkArea();
    }

    void EnsureOverlay()
    {
        var scale = Native.WorkArea(Config.PosX == -1 && Config.PosY == -1
            ? new Windows.Graphics.PointInt32(0, 0)
            : new Windows.Graphics.PointInt32(Config.PosX, Config.PosY)).Scale;
        if (overlay != null && overlay.NeedsRecreate(scale))
        {
            overlay.DisposeWindow();
            overlay = null;
        }
        overlay ??= new FpsHudWindow(scale);
        overlay.UpdateHud();
    }

    void Launch(int flags)
    {
        if (Exiting) return;
        if ((flags & Program.Hud) != 0) Config.Enabled = true;
        bool theme = (flags & (Program.Light | Program.Dark)) != 0;
        if (theme) Config.IsDark = (flags & Program.Dark) != 0;
        bool lang = (flags & (Program.LangZh | Program.LangEn)) != 0;
        if (lang) Lang.SetZh((flags & Program.LangZh) != 0);
        ApplySettings(theme || lang);
        if (lang)
        {
            tray?.UpdateTip();
            Refresh();
            Sample();
        }
        int page = flags & 7;
        if (page is >= 1 and <= 4) Open(page - 1);
        if ((flags & Program.Flyout) != 0)
        {
            reopenFlyoutPending = false;
            reopenFlyout?.Stop();
            ShowFlyout();
        }
    }

    internal void Open(int page)
    {
        reopenFlyoutPending = false;
        reopenFlyout?.Stop();
        flyout?.AppWindow.Hide();
        main.ShowPage(page);
    }

    internal void ToggleTheme()
    {
        Config.IsDark = !Config.IsDark;
        ApplySettings(true);
    }

    internal void ToggleLanguage()
    {
        Lang.SetZh(!Lang.IsZh);
        tray?.UpdateTip();
        ApplySettings(true);
        Refresh();
        Sample();
    }

    internal void ApplySettings(bool saveUi = false)
    {
        if (saveUi)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settings));
                File.WriteAllText(settings, $"Theme={Theme}\r\nLang={(Lang.IsZh ? "zh" : "en")}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HardwareError = Lang.T("无法保存设置 ", "Failed to save settings ") + ex.Message;
                DeviceChanged?.Invoke();
            }
        }
        Config.Save();
        SettingsChanged?.Invoke();
        if (Config.Enabled) EnsureOverlay();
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
            if (Config.Enabled) EnsureOverlay();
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

    internal async Task<string> SwitchOpenGlEngine(bool native)
    {
        if (Exiting || OglBusy) return null;
        if (Device?.Graphics is { } cur && !string.IsNullOrEmpty(cur.AdapterKeyPath) && cur.IsNativeFreedrenoActive == native)
            return null;
        OglBusy = true;
        HardwareError = null;
        DeviceChanged?.Invoke();
        string error = null;
        try
        {
            error = await Task.Run(() => CompatManager.TrySetOpenGlEngine(native, out string err) ? null : err);
            if (error == "NEED_ADMIN")
            {
                using var process = Process.Start(new ProcessStartInfo {
                    FileName = Environment.ProcessPath, UseShellExecute = true, Verb = "runas",
                    Arguments = "--gfx-set-ogl " + (native ? "freedreno" : "zink")
                });
                if (process == null) throw new InvalidOperationException(Lang.T("无法启动管理员进程", "Elevation failed"));
                await process.WaitForExitAsync();
                error = process.ExitCode == 0 ? null : Lang.T($"切换失败 ({process.ExitCode})", $"Switch failed ({process.ExitCode})");
            }
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            OglBusy = false;
            HardwareError = error;
            Refresh();
        }
        return error;
    }

    internal void ExitApp()
    {
        if (Exiting) return;
        Exiting = true;
        reopenFlyout?.Stop();
        sampling.Stop();
        syncing.Stop();
        telemetry.Stop();
        tray.Dispose();
        main.Flush();
        overlay?.DisposeWindow();
        flyout?.DisposeWindow();
        main.Close();
        Exit();
    }
}
