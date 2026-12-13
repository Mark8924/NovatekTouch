using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using ShengGraphicsCompat;
using Windows.Storage.Pickers;

namespace ShengControlCenter;

public sealed partial class GraphicsCompatPage : Page
{
    static readonly CompatMode[] Modes = [CompatMode.Auto, CompatMode.DxvkDx9, CompatMode.DxvkDx8, CompatMode.CncDdraw];
    readonly List<GameCompatEntry> games = CompatManager.LoadEntries();
    readonly App app = App.Instance;
    bool driverBusy;
    bool accelBusy;
    bool windowedOptUpdating;

    public GraphicsCompatPage()
    {
        InitializeComponent();
        WindowedGameOpt.Toggled += ToggleWindowedGameOpt;
        app.DeviceChanged += UpdateDriver;
        app.SettingsChanged += ApplyLang;
        ApplyLang();
        UpdateWindowedGameOpt();
    }

    void SetDriverStatus(string text)
    {
        DriverStatus.Text = text ?? "";
        DriverStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void SetStatus(string text)
    {
        Status.Text = text ?? "";
        Status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void ApplyLang()
    {
        PageTitle.Text = Lang.T("图形与加速", "Graphics");
        OglSection.Text = Lang.T("OpenGL 引擎", "OpenGL Engine");
        WindowedOptSection.Text = Lang.T("窗口化游戏优化", "Windowed Game Optimization");
        AutomationProperties.SetName(WindowedGameOpt, WindowedOptSection.Text);
        GameSection.Text = Lang.T("单游戏加速", "Per-Game Compatibility");
        ScanBtn.Content = Lang.T("扫描运行中", "Scan Running");
        BrowseBtn.Content = Lang.T("添加游戏", "Add Game");
        SyncBtn.Content = Lang.T("更新全部", "Update All");
        UpdateDriver();
        DrawGames();
    }

    static bool ReadWindowedGameOpt()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            string val = key?.GetValue("DirectXUserGlobalSettings") as string ?? "";
            foreach (string part in val.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Trim().Equals("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    static void WriteWindowedGameOpt(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
        string existing = key?.GetValue("DirectXUserGlobalSettings") as string ?? "";
        var parts = new List<string>();
        bool replaced = false;
        foreach (string raw in existing.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("SwapEffectUpgradeEnable=", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("SwapEffectUpgradeEnable=" + (enable ? "1" : "0"));
                replaced = true;
            }
            else if (trimmed.Length > 0)
            {
                parts.Add(trimmed);
            }
        }
        if (!replaced) parts.Add("SwapEffectUpgradeEnable=" + (enable ? "1" : "0"));
        key?.SetValue("DirectXUserGlobalSettings", string.Join(";", parts) + ";", RegistryValueKind.String);
    }

    void UpdateWindowedGameOpt()
    {
        windowedOptUpdating = true;
        WindowedGameOpt.IsOn = ReadWindowedGameOpt();
        windowedOptUpdating = false;
    }

    void ToggleWindowedGameOpt(object sender, RoutedEventArgs e)
    {
        if (windowedOptUpdating) return;
        try
        {
            WriteWindowedGameOpt(WindowedGameOpt.IsOn);
        }
        catch (Exception ex)
        {
            SetDriverStatus(Lang.T("设置失败 ", "Failed: ") + ex.Message);
            UpdateWindowedGameOpt();
        }
    }

    void UpdateDriver()
    {
        var state = app.Device?.Graphics ?? CompatManager.ReadOpenGlState();
        bool found = !string.IsNullOrEmpty(state.AdapterKeyPath);
        bool nativeActive = found && state.IsNativeFreedrenoActive;
        Zink.IsEnabled = found && !driverBusy;
        Freedreno.IsEnabled = found && state.HasNativeFreedreno64 && !driverBusy;
        Zink.Content = (!nativeActive && found ? "✓ " : "") + "Zink";
        Freedreno.Content = (nativeActive ? "✓ " : "") + "Freedreno";
        Style accent = Application.Current.Resources["AccentButtonStyle"] as Style;
        Zink.Style = (!nativeActive && found) ? accent : null;
        Freedreno.Style = nativeActive ? accent : null;
    }

    void UseZink(object sender, RoutedEventArgs e) => Switch(false);
    void UseNative(object sender, RoutedEventArgs e) => Switch(true);

    async void Switch(bool native)
    {
        if (driverBusy) return;
        driverBusy = true;
        Zink.IsEnabled = false;
        Freedreno.IsEnabled = false;
        Drivers.IsHitTestVisible = false;
        Drivers.Opacity = 0.6;
        SetDriverStatus(null);
        try
        {
            string error = await Task.Run(() => CompatManager.TrySetOpenGlEngine(native, out string err) ? null : err);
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
            SetDriverStatus(error);
        }
        catch (Exception ex) { SetDriverStatus(ex.Message); }
        finally
        {
            driverBusy = false;
            Drivers.IsHitTestVisible = true;
            Drivers.Opacity = 1.0;
            UpdateDriver();
            app.Refresh();
        }
    }

    async Task<bool> Confirm(string title, string message, string yes)
    {
        var dialog = new ContentDialog { Title = title, Content = message, PrimaryButtonText = yes,
            CloseButtonText = Lang.T("取消", "Cancel"), XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    async Task Run(Func<Task> action)
    {
        if (accelBusy) return;
        accelBusy = true;
        Accelerator.IsHitTestVisible = false;
        Accelerator.Opacity = 0.7;
        try { await action(); }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally
        {
            accelBusy = false;
            Accelerator.IsHitTestVisible = true;
            Accelerator.Opacity = 1.0;
        }
    }

    static Border Badge(string text, bool warning = false) => new()
    {
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, warning ? (byte)230 : (byte)26,
            warning ? (byte)132 : (byte)150, warning ? (byte)20 : (byte)220)),
        Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(4),
        Child = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap }
    };

    async void Scan(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        Candidates.Children.Clear();
        SetStatus(null);
        var list = await Task.Run(CompatManager.ScanRunningProcesses);
        if (list.Count == 0) SetStatus(Lang.T("未找到运行中的游戏", "No running games found"));
        foreach (var item in list)
        {
            var info = new StackPanel { Spacing = 4 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(Badge(item.LiveApi));
            header.Children.Add(new TextBlock { Text = item.ProcessName + "    " + item.Analysis.ArchLabel() });
            info.Children.Add(header);
            info.Children.Add(new TextBlock { Text = item.ExePath, TextWrapping = TextWrapping.Wrap });
            if (item.Analysis.HasAntiCheat) info.Children.Add(Badge(Lang.T("反作弊 ", "Anti-Cheat: ") + item.Analysis.AntiCheatName, true));
            var button = new Button { Content = info, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left };
            button.Click += async (_, _) => await Run(() => Add(item.ExePath, !item.LoadedOldDxLive, item.LiveApi));
            Candidates.Children.Add(button);
        }
    });

    async void Browse(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, app.MainHandle);
        picker.FileTypeFilter.Add(".exe");
        var file = await picker.PickSingleFileAsync();
        if (file != null) await Add(file.Path, true, null);
    });

    async Task Add(string file, bool automatic, string liveApi)
    {
        if (games.Exists(g => string.Equals(g.ExePath, file, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus(Lang.T("已在列表中", "Already added"));
            return;
        }
        var a = await Task.Run(() => PeAnalyzer.Analyze(file));
        if (a.Arch == PeArch.Arm64) { SetStatus(Lang.T("原生 ARM64 无需兼容层", "Native ARM64 needs no compatibility layer")); return; }
        if (a.Arch == PeArch.Unknown) { SetStatus(Lang.T("无法识别架构", "Unknown architecture")); return; }
        if (a.ImportsModernApi && !(a.ImportsD3d9 || a.ImportsD3d8 || a.ImportsDdraw) &&
            !await Confirm(a.ModernApiName, Lang.T("继续添加？", "Add anyway?"), Lang.T("添加", "Add"))) return;
        if (a.HasAntiCheat)
        {
            if (!await Confirm(Lang.T("反作弊", "Anti-Cheat"), a.AntiCheatName, Lang.T("仅添加", "Add Only"))) return;
            automatic = false;
        }
        var game = new GameCompatEntry { ExePath = file, DisplayName = Path.GetFileNameWithoutExtension(file),
            Arch = a.Arch, Mode = a.RecommendedMode(), DetectedApi = liveApi ?? a.ApiLabel(),
            HasAntiCheat = a.HasAntiCheat, AntiCheatName = a.AntiCheatName };
        games.Add(game);
        Candidates.Children.Clear();
        if (automatic) await Deploy(game);
        else SetStatus(null);
        Save();
    }

    async Task<bool> Deploy(GameCompatEntry game, bool batch = false)
    {
        var current = await Task.Run(() => PeAnalyzer.Analyze(game.ExePath));
        game.HasAntiCheat = current.HasAntiCheat || game.HasAntiCheat;
        if (current.HasAntiCheat) game.AntiCheatName = current.AntiCheatName;
        if (game.HasAntiCheat && (batch || !await Confirm(Lang.T("反作弊", "Anti-Cheat"),
            game.AntiCheatName, Lang.T("启用", "Enable")))) return false;
        var result = await Task.Run(() => (Ok: CompatManager.Deploy(game, out string msg), Message: msg));
        SetStatus(result.Ok ? null : result.Message);
        return result.Ok;
    }

    async void Sync(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        int count = 0, skipped = 0;
        foreach (var g in games)
        {
            if (!g.Enabled) continue;
            if (await Deploy(g, true)) count++; else skipped++;
        }
        SetStatus(Lang.T($"已更新 {count}，跳过 {skipped}", $"Updated {count}, skipped {skipped}"));
        Save();
    });

    void Save()
    {
        CompatManager.SaveEntries(games);
        DrawGames();
    }

    void DrawGames()
    {
        Games.Children.Clear();
        foreach (var game in games)
        {
            var card = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 8) };
            card.Children.Add(new TextBlock { Text = $"{game.DisplayName}    {game.Arch}    {game.DetectedApi}",
                TextWrapping = TextWrapping.Wrap, FontSize = 16 });
            card.Children.Add(new TextBlock { Text = game.ExePath, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            if (game.HasAntiCheat) card.Children.Add(Badge(Lang.T("反作弊 ", "Anti-Cheat: ") + game.AntiCheatName, true));
            var mode = new ComboBox { MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { Lang.T("自动", "Auto"), "DXVK DX9", "DXVK DX8", "cnc-ddraw DX7" },
                SelectedIndex = Array.IndexOf(Modes, game.Mode) };
            mode.SelectionChanged += async (_, _) => await Run(async () =>
            {
                if (mode.SelectedIndex < 0 || Modes[mode.SelectedIndex] == game.Mode) return;
                var old = game.Mode;
                game.Mode = Modes[mode.SelectedIndex];
                if (game.Enabled && !await Deploy(game)) game.Mode = old;
                Save();
            });
            card.Children.Add(mode);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var toggle = new Button { Content = game.Enabled ? Lang.T("还原", "Restore") : Lang.T("启用", "Enable") };
            toggle.Click += async (_, _) => await Run(async () =>
            {
                if (game.Enabled) Restore(game);
                else await Deploy(game);
                Save();
            });
            var open = new Button { Content = Lang.T("目录", "Folder") };
            open.Click += async (_, _) => await Run(() =>
            {
                if (Directory.Exists(game.GameDir)) Process.Start(new ProcessStartInfo(game.GameDir) { UseShellExecute = true });
                return Task.CompletedTask;
            });
            var remove = new Button { Content = Lang.T("移除", "Remove") };
            remove.Click += async (_, _) => await Run(() =>
            {
                if (!game.Enabled || Restore(game)) games.Remove(game);
                Save();
                return Task.CompletedTask;
            });
            actions.Children.Add(toggle);
            actions.Children.Add(open);
            actions.Children.Add(remove);
            card.Children.Add(actions);
            Games.Children.Add(card);
        }
    }

    bool Restore(GameCompatEntry game)
    {
        bool ok = CompatManager.Restore(game, out string message);
        SetStatus(ok ? null : message);
        return ok;
    }
}
