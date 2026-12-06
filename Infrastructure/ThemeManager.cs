// Infrastructure/ThemeManager.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== ThemeManager.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.Windows;
    using Wpf.Ui.Appearance;

/// <summary>
/// 深浅色主题：交给 WPF-UI 的 ApplicationThemeManager。
/// 它只会切换 App.xaml 里那份 <c>ui:ThemesDictionary</c>，控件样式自动跟着变。
/// </summary>
public static class ThemeManager
{
    public static bool IsDark { get; private set; }

    /// <summary>读 Windows 的「应用模式」设置。</summary>
    public static bool IsSystemDark()
    {
        try
        {
            return ApplicationThemeManager.GetSystemTheme() is SystemTheme.Dark
                or SystemTheme.Glow
                or SystemTheme.CapturedMotion;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>命令行 --theme dark|light 优先，其次跟随系统。</summary>
    public static bool ResolveStartupTheme(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--theme", StringComparison.OrdinalIgnoreCase)) continue;
            var v = args[i + 1];
            if (v.Equals("dark", StringComparison.OrdinalIgnoreCase)) return true;
            if (v.Equals("light", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return IsSystemDark();
    }

    public static void Apply(bool dark)
    {
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        IsDark = dark;
    }
}
}

