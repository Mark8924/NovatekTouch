using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ShengControlCenter;

internal static class Program
{
    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(uint processId);

    internal static readonly string[] Pages = { "home", "audio", "graphics", "fps" };
    // A bounded message payload, never a command line from another process.
    internal const int Flyout = 8, Hud = 16, Light = 32, Dark = 64, LangZh = 128, LangEn = 256;

    static int ParseLaunch(string[] args)
    {
        int flags = 0;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--eq": flags = (flags & ~7) | 2; break;
                case "--gfx": flags = (flags & ~7) | 3; break;
                case "--show-page" when ++i < args.Length:
                    int index = Array.IndexOf(Pages, args[i].ToLowerInvariant());
                    if (index < 0) return -1;
                    flags = (flags & ~7) | (index + 1);
                    break;
                case "--show-flyout": flags |= Flyout; break;
                case "--show-hud": flags |= Hud; break;
                case "--theme" when ++i < args.Length:
                    int theme = args[i].ToLowerInvariant() switch { "light" => Light, "dark" => Dark, _ => 0 };
                    if (theme == 0) return -1;
                    flags = (flags & ~(Dark | Light)) | theme;
                    break;
                case "--lang" when ++i < args.Length:
                    int lang = args[i].ToLowerInvariant() switch { "zh" => LangZh, "en" => LangEn, _ => 0 };
                    if (lang == 0) return -1;
                    flags = (flags & ~(LangZh | LangEn)) | lang;
                    break;
                default: return -1;
            }
        }
        return flags;
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0) AttachConsole(uint.MaxValue);
        if (HardwareBackend.RunCli(args) is int result) return result;
        int request = ParseLaunch(args);
        if (request < 0)
        {
            Console.Error.WriteLine("Invalid arguments. Use --show-page home|audio|graphics|fps, --show-flyout, --show-hud, --theme light|dark or --lang zh|en.");
            return 2;
        }

        using var mutex = new Mutex(true, HardwareBackend.MutexName, out bool created);
        if (!created)
        {
            HardwareBackend.NotifyLegacy();
            return request == 0 || TrayIconService.Forward(request) ? 0 : 1;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            new App(request);
        });
        return 0;
    }
}
