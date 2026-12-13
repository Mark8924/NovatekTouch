using System;
using System.Globalization;

internal static class Lang
{
    internal static bool IsZh { get; private set; } = DetectSystemZh();

    internal static bool DetectSystemZh() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

    internal static void SetZh(bool zh) => IsZh = zh;

    internal static string T(string zh, string en) => IsZh ? zh : en;
}
