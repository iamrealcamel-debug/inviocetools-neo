// Infrastructure/AppInfo.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== AppInfo.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.Reflection;
    using System.IO;

/// <summary>程序集信息（标题栏、日志抬头里显示用）。</summary>
public static class AppInfo
{
    /// <summary>产品版本，取自项目文件里的 InformationalVersion。</summary>
    public static string Version { get; } = ResolveVersion();

    public static string ProductName => "差旅费发票整理汇总工具";
        /// <summary>发布日期（自动取编译时间，每次构建自动更新）。</summary>
    public static string BuildDate { get; } = ResolveBuildDate();

    private static string ResolveBuildDate()
    {
        try
        {
            var path = Environment.ProcessPath ?? Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return File.GetLastWriteTime(path).ToString("yyyy-MM-dd");
        }
        catch { }
        return DateTime.Now.ToString("yyyy-MM-dd");
    }

    private static string ResolveVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            // "2.0.0+abc123" 这种带源码哈希的，只取版本号
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "2.0.0";
    }
}
}

