// Infrastructure/UiSettings.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== UiSettings.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.IO;
    using System.Text.Json;

/// <summary>
/// 界面上的少量偏好（报销人、报销标题等），存到
/// %LOCALAPPDATA%\InvoiceTool\ui.json，下次打开自动带出来。
/// 写不进去就静默忽略——不影响功能。
/// </summary>
public static class UiSettings
{
    private sealed class Data
    {
        public string Reimburser { get; set; } = "";
        public string ReportTitle { get; set; } = "";   // ★ 新增：报销标题

        /// <summary>历史查重开关，默认开；老配置文件里没这个字段，反序列化后仍是 true。</summary>
        public bool CheckHistory { get; set; } = true;
    }

    private static readonly object Gate = new();
    private static Data? _data;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InvoiceTool",
        "ui.json");

    public static string Reimburser
    {
        get => Load().Reimburser;
        set
        {
            var data = Load();
            if (data.Reimburser == (value ?? "")) return;
            data.Reimburser = value ?? "";
            Save(data);
        }
    }

    // ★ 新增：报销标题持久化
    public static string ReportTitle
    {
        get => Load().ReportTitle;
        set
        {
            var data = Load();
            if (data.ReportTitle == (value ?? "")) return;
            data.ReportTitle = value ?? "";
            Save(data);
        }
    }

    /// <summary>「历史查重」：生成汇总前对照历史记录提示重复票（仅提示，不剔除）。</summary>
    public static bool CheckHistory
    {
        get => Load().CheckHistory;
        set
        {
            var data = Load();
            if (data.CheckHistory == value) return;
            data.CheckHistory = value;
            Save(data);
        }
    }

    private static Data Load()
    {
        lock (Gate)
        {
            if (_data != null) return _data;

            try
            {
                var path = FilePath;
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    _data = JsonSerializer.Deserialize<Data>(json) ?? new Data();
                }
                else
                {
                    _data = new Data();
                }
            }
            catch
            {
                _data = new Data();
            }

            return _data;
        }
    }

    private static void Save(Data data)
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(data));
        }
        catch
        {
            // 存不了就算了，下次重新填
        }
    }
}
}

