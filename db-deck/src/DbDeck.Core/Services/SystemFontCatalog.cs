using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DbDeck.Core.Services;

/// <summary>
/// dbx <c>list_system_fonts</c>（<c>font_kit::SystemSource::all_families</c>）的跨平台实现：
/// 返回去空白、去重、按序排列的系统字体族名；读取失败时返回空列表（不抛异常）。
/// </summary>
public static class SystemFontCatalog
{
    /// <summary>读取系统字体族名（结果已排序去重）。</summary>
    public static IReadOnlyList<string> ListFamilies()
    {
        try
        {
            IEnumerable<string> names;
            if (OperatingSystem.IsWindows()) names = WindowsFontFamilies();
            else names = UnixFontFamilies();
            return new SortedSet<string>(names.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.Ordinal).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    [SupportedOSPlatform("windows")]
    static IEnumerable<string> WindowsFontFamilies()
    {
        var names = new List<string>();
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using RegistryKey? baseKey = RegistryKey.OpenBaseKey(hive, view);
                using RegistryKey? fonts = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (fonts is null) continue;
                foreach (string valueName in fonts.GetValueNames())
                {
                    // 值名形如 "Segoe UI (TrueType)" / "Arial Bold (TrueType)" / "SimSun & NSimSun (TrueType)"。
                    string family = valueName;
                    int paren = family.IndexOf(" (", StringComparison.Ordinal);
                    if (paren > 0) family = family[..paren];
                    family = family.Trim();
                    if (family.Length == 0) continue;
                    // 列宽/货币/符号等非字体族控件的注册项不以字体文件身份出现时仍保留原名；这里只做名称清理。
                    names.Add(family);
                }
            }
        }
        return names;
    }

    static IEnumerable<string> UnixFontFamilies()
    {
        var startInfo = new ProcessStartInfo("fc-list", ": family")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process? process = Process.Start(startInfo);
        if (process is null) return Array.Empty<string>();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(5000);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string part in line.Split(','))
            {
                string family = part.Trim();
                if (family.Length > 0) names.Add(family);
            }
        }
        return names;
    }
}
