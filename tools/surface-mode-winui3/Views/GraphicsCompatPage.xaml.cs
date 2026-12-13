using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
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
        UpdateDriver();
        UpdateWindowedGameOpt();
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
            WindowedOptNote.Text = WindowedGameOpt.IsOn
                ? "已开启：旧版 Direct3D 10/11 游戏的传统拷贝交换链将自动升级为 Flip-Model 零拷贝呈现，重启游戏后生效。"
                : "已关闭：恢复系统默认交换链策略，重启游戏后生效。";
        }
        catch (Exception ex)
        {
            WindowedOptNote.Text = "设置失败 " + ex.Message;
            UpdateWindowedGameOpt();
        }
    }

    void UpdateDriver()
    {
        var state = app.Device?.Graphics ?? CompatManager.ReadOpenGlState();
        bool found = !string.IsNullOrEmpty(state.AdapterKeyPath);
        string activeName = state.IsNativeFreedrenoActive ? "原生 Freedreno" : "Zink 转译";
        if (found && state.UsesDispatcher)
        {
            Engine.Text = $"{state.AdapterDesc}    {activeName}（免重启即时生效）\n" +
                $"64 位    {state.EffectiveOgl64}\n32 位    {state.EffectiveOgl32}";
            DriverNote.Text = "支持免重启即时切换：点击切换后，重新启动 OpenGL 游戏即可使用新引擎，无需重启平板。";
        }
        else if (found)
        {
            Engine.Text = $"{state.AdapterDesc}    {activeName}\n" +
                $"64 位    {state.CurrentOgl64}\n32 位    {state.CurrentOgl32}";
            DriverNote.Text = "当前为旧版驱动注册模式，切换后重启平板生效；升级 Adreno 740 v2.18.11+ 后支持免重启即时切换。";
        }
        else
        {
            Engine.Text = "未检测到 Adreno 740 驱动";
        }
        bool nativeActive = found && state.IsNativeFreedrenoActive;
        Zink.IsEnabled = found && !driverBusy;
        Freedreno.IsEnabled = found && state.HasNativeFreedreno64 && !driverBusy;
        Zink.Content = (!nativeActive && found ? "✓ " : "") + "Zink 转译 (默认)";
        Freedreno.Content = (nativeActive ? "✓ " : "") + "原生 Freedreno (实验性)";
        Style accent = Application.Current.Resources["AccentButtonStyle"] as Style;
        Zink.Style = (!nativeActive && found) ? accent : null;
        Freedreno.Style = nativeActive ? accent : null;
        Pack.Text = CompatManager.GetCompatPackVersion();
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
        DriverStatus.Text = "正在切换 OpenGL 引擎";
        try
        {
            string error = await Task.Run(() => CompatManager.TrySetOpenGlEngine(native, out string err) ? null : err);
            if (error == "NEED_ADMIN")
            {
                using var process = Process.Start(new ProcessStartInfo {
                    FileName = Environment.ProcessPath, UseShellExecute = true, Verb = "runas",
                    Arguments = "--gfx-set-ogl " + (native ? "freedreno" : "zink")
                });
                if (process == null) throw new InvalidOperationException("无法启动管理员进程");
                await process.WaitForExitAsync();
                error = process.ExitCode == 0 ? null : $"切换失败（{process.ExitCode}）";
            }
            var after = CompatManager.ReadOpenGlState();
            if (error != null)
            {
                DriverStatus.Text = error;
            }
            else if (after.UsesDispatcher)
            {
                DriverStatus.Text = native
                    ? "已立即切换为「原生 Freedreno」，重新启动游戏即可生效（无需重启平板）"
                    : "已立即切换为「Zink 转译 (默认)」，重新启动游戏即可生效（无需重启平板）";
            }
            else
            {
                DriverStatus.Text = native
                    ? "已切换为「原生 Freedreno (实验性)」，重启平板后生效"
                    : "已恢复为「Zink 转译 (默认)」，重启平板后生效";
            }
        }
        catch (Exception ex) { DriverStatus.Text = "未完成切换 " + ex.Message; }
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
            CloseButtonText = "取消", XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    async Task Run(Func<Task> action)
    {
        if (accelBusy) return;
        accelBusy = true;
        Accelerator.IsHitTestVisible = false;
        Accelerator.Opacity = 0.7;
        try { await action(); }
        catch (Exception ex) { Status.Text = ex.Message; }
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
        Status.Text = "正在识别图形接口";
        var list = await Task.Run(CompatManager.ScanRunningProcesses);
        Status.Text = list.Count == 0 ? "未找到正在运行的游戏，可手动添加。" : "选择要添加的程序，旧版 DirectX 游戏优先显示。";
        foreach (var item in list)
        {
            var info = new StackPanel { Spacing = 4 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(Badge(item.LiveApi));
            header.Children.Add(new TextBlock { Text = item.ProcessName + "    " + item.Analysis.ArchLabel() });
            info.Children.Add(header);
            info.Children.Add(new TextBlock { Text = item.ExePath, TextWrapping = TextWrapping.Wrap });
            if (item.Analysis.HasAntiCheat) info.Children.Add(Badge("检测到反作弊组件 " + item.Analysis.AntiCheatName, true));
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
            Status.Text = "该游戏已在列表中";
            return;
        }
        var a = await Task.Run(() => PeAnalyzer.Analyze(file));
        if (a.Arch == PeArch.Arm64) { Status.Text = "原生 ARM64 应用无需兼容加速"; return; }
        if (a.Arch == PeArch.Unknown) { Status.Text = "无法识别程序架构"; return; }
        if (a.ImportsModernApi && !(a.ImportsD3d9 || a.ImportsD3d8 || a.ImportsDdraw) &&
            !await Confirm("已支持现代图形接口", $"检测到 {a.ModernApiName}，通常无需额外加速。", "继续添加")) return;
        if (a.HasAntiCheat)
        {
            if (!await Confirm("反作弊提醒", $"检测到 {a.AntiCheatName}，第三方图形库可能导致游戏报错或账号受限。", "仅加入列表")) return;
            automatic = false;
        }
        var game = new GameCompatEntry { ExePath = file, DisplayName = Path.GetFileNameWithoutExtension(file),
            Arch = a.Arch, Mode = a.RecommendedMode(), DetectedApi = liveApi ?? a.ApiLabel(),
            HasAntiCheat = a.HasAntiCheat, AntiCheatName = a.AntiCheatName };
        games.Add(game);
        Candidates.Children.Clear();
        if (automatic) await Deploy(game);
        else Status.Text = "已添加，请关闭游戏后再启用加速";
        Save();
    }

    async Task<bool> Deploy(GameCompatEntry game, bool batch = false)
    {
        var current = await Task.Run(() => PeAnalyzer.Analyze(game.ExePath));
        game.HasAntiCheat = current.HasAntiCheat || game.HasAntiCheat;
        if (current.HasAntiCheat) game.AntiCheatName = current.AntiCheatName;
        if (game.HasAntiCheat && (batch || !await Confirm("反作弊提醒",
            $"目录包含 {game.AntiCheatName}，第三方图形库可能导致游戏报错或账号受限。", "仍要启用"))) return false;
        var result = await Task.Run(() => (Ok: CompatManager.Deploy(game, out string msg), Message: msg));
        Status.Text = result.Message;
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
        Status.Text = $"已更新 {count} 个游戏，跳过或失败 {skipped} 个";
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
        if (games.Count == 0) Games.Children.Add(new TextBlock { Text = "尚未添加游戏" });
        foreach (var game in games)
        {
            var card = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 8) };
            card.Children.Add(new TextBlock { Text = $"{game.DisplayName}    {game.Arch}    {game.DetectedApi}",
                TextWrapping = TextWrapping.Wrap, FontSize = 16 });
            card.Children.Add(new TextBlock { Text = game.ExePath, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            if (game.HasAntiCheat) card.Children.Add(Badge("反作弊组件    " + game.AntiCheatName, true));
            var mode = new ComboBox { MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "智能自动（免判断 DX7/8/9）", "DXVK DX9", "DXVK DX8", "cnc-ddraw DX7" },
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
            var toggle = new Button { Content = game.Enabled ? "还原关闭" : "启用加速" };
            toggle.Click += async (_, _) => await Run(async () =>
            {
                if (game.Enabled) Restore(game);
                else await Deploy(game);
                Save();
            });
            var open = new Button { Content = "打开目录" };
            open.Click += async (_, _) => await Run(() =>
            {
                if (Directory.Exists(game.GameDir)) Process.Start(new ProcessStartInfo(game.GameDir) { UseShellExecute = true });
                return Task.CompletedTask;
            });
            var remove = new Button { Content = "移除" };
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
        Status.Text = message;
        return ok;
    }
}
