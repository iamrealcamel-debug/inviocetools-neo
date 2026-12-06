// Infrastructure/Diagnostics.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== Diagnostics.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.Diagnostics;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Security.Principal;
    using System.Text;

/// <summary>
/// 环境诊断（InvoiceTool.exe --diagnose）。
/// 客户说「打不开 / 写不了」时，把进程环境一次性列出来：
/// 不依赖写文件，直接弹窗显示（Ctrl+C 可复制）。
/// </summary>
public static class Diagnostics
{
    /// <summary>一句话环境摘要，写进日志用（用户 / 管理员 / 完整性级别 / 令牌类型 / 会话 / 父进程）。</summary>
    public static string EnvironmentLine()
        => $"用户 {Environment.UserName}（{Environment.UserDomainName}）"
         + $"  管理员 {(IsAdministrator() ? "是" : "否")}"
         + $"  完整性级别 {IntegrityLevel()}"
         + $"  受限令牌 {TokenFlags()}"
         + $"  会话 {SafeSessionId()}"
         + $"  父进程 {ParentProcessName()}";

    /// <summary>是谁启动了本进程（explorer.exe = 正常双击；其它名字说明被某个工具/沙箱拉起）。</summary>
    public static string ParentProcessName()
    {
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(
                Process.GetCurrentProcess().Handle, 0, ref info,
                Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);

            if (status != 0) return "未知";

            int pid = (int)info.InheritedFromUniqueProcessId;
            if (pid <= 0) return "未知";

            using var parent = Process.GetProcessById(pid);
            return $"{parent.ProcessName}.exe（PID {pid}）";
        }
        catch
        {
            return "未知";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength, out int returnLength);

    /// <summary>
    /// 判断令牌里有没有「RESTRICTED」(S-1-5-12) 或 AppContainer (S-1-15-2-*)。
    /// 前者是 SRP/AppLocker「基本用户」或 CreateRestrictedToken 的产物，
    /// 后者是被沙箱/容器化启动的产物——两者都会导致「写不了正常目录」。
    /// </summary>
    public static string TokenFlags()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var groups = identity.Groups?.Select(g => g.Value).ToList() ?? [];

            var flags = new List<string>();
            if (groups.Contains("S-1-5-12")) flags.Add("RESTRICTED");
            if (groups.Any(s => s.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase)))
                flags.Add("AppContainer");
            if (groups.Any(s => s.StartsWith("S-1-15-3-", StringComparison.OrdinalIgnoreCase)))
                flags.Add("Capability");

            return flags.Count == 0 ? "无" : string.Join(" + ", flags);
        }
        catch
        {
            return "未知";
        }
    }

    /// <summary>进程运行在受限（低完整性）环境里——写任何正常目录都会失败。</summary>
    public static bool IsRestricted
    {
        get
        {
            var text = IntegrityLevel();
            return text.StartsWith("Low", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("Untrusted", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 进程的完整性级别（Mandatory Integrity Level）。
    /// 「只能写自己目录、别处全是 Access denied」通常就是这里出来的（Low / AppContainer）。
    /// </summary>
    public static string IntegrityLevel()
    {
        IntPtr token = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token)) return "未知";

            GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out var needed);
            if (needed <= 0) return "未知";

            buffer = Marshal.AllocHGlobal(needed);
            if (!GetTokenInformation(token, TokenIntegrityLevelClass, buffer, needed, out _)) return "未知";

            var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buffer);
            var sid = label.Label.Sid;
            if (sid == IntPtr.Zero) return "未知";

            var countPtr = GetSidSubAuthorityCount(sid);
            if (countPtr == IntPtr.Zero) return "未知";
            int count = Marshal.ReadByte(countPtr);   // 返回的是"指向字节的指针"，必须解引用
            if (count <= 0) return "未知";

            var ridPtr = GetSidSubAuthority(sid, (uint)(count - 1));
            if (ridPtr == IntPtr.Zero) return "未知";
            var rid = Marshal.ReadInt32(ridPtr);

            var name = rid switch
            {
                0x0000 => "Untrusted",
                0x1000 => "Low",
                0x2000 => "Medium",
                0x2100 => "MediumPlus",
                0x3000 => "High",
                0x3100 => "HighPlus",
                0x4000 => "System",
                _ => "Other",
            };

            return $"{name}（0x{rid:X4}）";
        }
        catch
        {
            return "未知";
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public int Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int informationClass,
                                                   IntPtr information, int length, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    public static string BuildReport()
    {
        var sb = new StringBuilder();

        sb.AppendLine("=== InvoiceTool 环境诊断 ===");
        sb.AppendLine();

        sb.AppendLine($"[程序]  版本 {AppInfo.Version}");
        sb.AppendLine($"        目录 {AppContext.BaseDirectory}");
        sb.AppendLine($"        文件 {Environment.ProcessPath}");
        sb.AppendLine($"        工作目录 {Environment.CurrentDirectory}");
        sb.AppendLine();

        sb.AppendLine($"[系统]  {Environment.OSVersion}");
        sb.AppendLine($"        64 位进程 {Environment.Is64BitProcess}");
        sb.AppendLine();

        sb.AppendLine("[账户]");
        sb.AppendLine($"        用户 {Environment.UserName}（{Environment.UserDomainName}）");
        sb.AppendLine($"        管理员 {(IsAdministrator() ? "是" : "否")}");
        sb.AppendLine($"        进程会话 {SafeSessionId()}");
        sb.AppendLine();

        sb.AppendLine("[路径]");
        sb.AppendLine($"        LOCALAPPDATA   {Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)}");
        sb.AppendLine($"        TEMP           {Path.GetTempPath()}");
        sb.AppendLine($"        TMP            {Environment.GetEnvironmentVariable("TMP")}");
        sb.AppendLine($"        BUNDLE_EXTRACT {Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") ?? "（未设置，默认 %TEMP%\\.net）"}");
        sb.AppendLine();

        AppendWriteTests(sb);

        sb.AppendLine("[文件来源标记]");
        sb.AppendLine($"        程序是否带「来自网络」标记：{(HasMarkOfTheWeb(Environment.ProcessPath) ? "是（可能被限制运行）" : "否")}");
        sb.AppendLine();

        sb.AppendLine("把这段全文发回来即可定位（Ctrl+C 复制）");
        return sb.ToString();
    }

    /// <summary>保存失败时附在提示框里的现场信息：到底哪条路径写不进去。</summary>
    public static string BuildWriteFailureReport(string folder, Exception exception)
    {
        var sb = new StringBuilder();
        sb.AppendLine("写入失败：");
        sb.AppendLine($"  目标  {folder}");
        sb.AppendLine($"  异常  {exception.GetType().Name}: {exception.Message}");
        sb.AppendLine($"  环境  {EnvironmentLine()}");
        sb.AppendLine();
        AppendWriteTests(sb);
        sb.AppendLine($"管理员 {(IsAdministrator() ? "是" : "否")}    完整性级别 {IntegrityLevel()}    程序带网络标记 {(HasMarkOfTheWeb(Environment.ProcessPath) ? "是" : "否")}");
        return sb.ToString();
    }

    private static void AppendWriteTests(StringBuilder sb)
    {
        sb.AppendLine("[写权限实测]");

        var targets = new (string Label, string? Path)[]
        {
            ("程序目录", AppContext.BaseDirectory),
            ("LOCALAPPDATA\\InvoiceTool", Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InvoiceTool")),
            ("TEMP", Path.GetTempPath()),
            ("我的文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
        };

        foreach (var (label, path) in targets)
            sb.AppendLine($"        {label,-28} {TestWrite(path, out var detail)} {detail}");

        sb.AppendLine();
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string SafeSessionId()
    {
        try { return Process.GetCurrentProcess().SessionId.ToString(); }
        catch { return "?"; }
    }

    private static string? Combine(string root, string child)
        => string.IsNullOrEmpty(root) ? null : Path.Combine(root, child);

    private static string TestWrite(string? directory, out string detail)
    {
        detail = "";

        if (string.IsNullOrWhiteSpace(directory))
        {
            detail = "（路径为空）";
            return "✗";
        }

        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "x");
            try { File.Delete(probe); } catch { /* 删不掉无所谓 */ }
            return "✓";
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return "✗";
        }
    }

    private static bool HasMarkOfTheWeb(string? file)
    {
        if (string.IsNullOrEmpty(file)) return false;

        try
        {
            return File.Exists(file + ":Zone.Identifier");
        }
        catch
        {
            return false;
        }
    }
}
}

