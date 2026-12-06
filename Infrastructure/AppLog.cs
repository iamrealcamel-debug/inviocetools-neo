// Infrastructure/AppLog.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== AppLog.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.IO;

/// <summary>
/// 极简日志：启动与崩溃各记一行。
/// 用途很具体——客户说「双击没反应」时，能看出进程到底有没有起来、崩在哪。
///
/// 写日志的位置按顺序尝试：%LOCALAPPDATA%\InvoiceTool\logs → 程序目录\logs → %TEMP%\InvoiceTool-logs。
/// （有的机器把程序装在受保护目录、或限制了用户目录写入，多一层后备更稳。）
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 512 * 1024;

    private static string? _resolvedDirectory;

    /// <summary>实际可写的日志目录；全部失败时为 null。</summary>
    public static string? LogDirectory => _resolvedDirectory ??= ResolveDirectory();

    /// <summary>当前日志文件路径（没有可写目录时返回 null）。</summary>
    public static string? LogFile =>
        LogDirectory is { } dir ? Path.Combine(dir, "app.log") : null;

    public static void Startup(string version) =>
        Append($"=== 启动 v{version}  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  系统 {Environment.OSVersion.Version} ===");

    public static void Info(string message) => Append($"[{DateTime.Now:HH:mm:ss}] {message}");

    /// <summary>记录一次未处理异常，返回写好的日志文件路径（写不了就返回 null）。</summary>
    public static string? Crash(Exception? exception)
    {
        if (exception == null) return null;

        Append("！！！ 未处理异常");
        Append(exception.ToString());

        if (LogDirectory is not { } dir) return null;

        try
        {
            var path = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            File.WriteAllText(path, exception.ToString());
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InvoiceTool",
                "logs"),
            Path.Combine(AppContext.BaseDirectory, "logs"),
            Path.Combine(Path.GetTempPath(), "InvoiceTool-logs"),
        };

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;

            try
            {
                Directory.CreateDirectory(dir);

                // 空目录能建出来不代表能写文件，实际写一次探针
                var probe = Path.Combine(dir, ".write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);

                return dir;
            }
            catch
            {
                // 换下一个位置
            }
        }

        return null;
    }

    private static void Append(string line)
    {
        if (LogFile is not { } path) return;

        try
        {
            // 日志只用来排查，别无限长大
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes) info.Delete();

            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch
        {
            // 记日志失败不能影响主流程
        }
    }
}
}

