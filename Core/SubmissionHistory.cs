// Core/SubmissionHistory.cs —— 历史提交记录：每次成功生成汇总后落盘，供下次查重对照。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace InvoiceTool.Core;

/// <summary>历史里的一张发票：只存查重和展示要用的字段，不存 PDF 原文（体积大且无用）。</summary>
public sealed class SubmissionInvoice
{
    public string Number { get; set; } = "";

    public DateTime Date { get; set; }

    public string Seller { get; set; } = "";

    public decimal Total { get; set; }
}

/// <summary>一次成功的汇总提交（取消 / 失败 / 0 张有效票都不记）。</summary>
public sealed class SubmissionRecord
{
    public string Id { get; set; } = "";

    public DateTime Time { get; set; }

    public string Folder { get; set; } = "";

    public string Reimburser { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>生成的汇总 PDF 路径（目标目录不可写时可能在兜底目录）。</summary>
    public string Pdf { get; set; } = "";

    public List<SubmissionInvoice> Invoices { get; set; } = [];
}

/// <summary>查重命中：这张发票最近一次出现在哪次提交里。</summary>
public sealed record HistoryMatch(DateTime Time, string Folder);

/// <summary>
/// 历史提交记录：存 %LOCALAPPDATA%\InvoiceTool\history.json（与 ui.json 同目录），
/// 跟「这台电脑 + 这个用户」走，程序拷到哪都无所谓。
///
/// 语义是「审计线索」而不是「过滤器」：查重只提示、不剔除——
/// 同一个文件夹会分批跑好几次把漏掉的票补进汇总，历史重复是正常工作流，必须照常进汇总。
///
/// 容错：读失败按空历史继续（主流程不受影响），写失败由调用方记日志；
/// 文件损坏时先把坏文件挪成 .bad 留证据，再写新内容，不默默覆盖现场。
/// </summary>
public sealed class SubmissionHistory
{
    /// <summary>落盘文件：永远可写，与程序所在位置无关（程序目录可能只读 / 是 U 盘）。</summary>
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InvoiceTool",
        "history.json");

    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };

    private static readonly object Gate = new();

    private readonly List<SubmissionRecord> _submissions = [];

    /// <summary>归一化发票号 → 最近一次出现的提交。加载时构建，追加时增量维护。</summary>
    private readonly Dictionary<string, HistoryMatch> _index = new(StringComparer.Ordinal);

    /// <summary>读取时文件坏了：追加前先把它挪成 .bad，避免新内容直接覆盖坏文件。</summary>
    private readonly bool _loadFailed;

    private SubmissionHistory() { }

    /// <summary>历史里共有多少次提交（0 = 首次使用，查重静默不打扰）。</summary>
    public int Count => _submissions.Count;

    /// <summary>
    /// 读历史。文件不存在 → 空历史、error 为空（首次使用，正常）；
    /// 文件损坏 → 空历史、error 带原因（调用方提示一次，本次不查重）。
    /// </summary>
    public static SubmissionHistory Load(out string? error)
    {
        error = null;
        var history = new SubmissionHistory();

        try
        {
            if (!File.Exists(FilePath)) return history;

            var data = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(FilePath));
            if (data?.Submissions != null)
            {
                foreach (var record in data.Submissions)
                    history.Add(record);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            history = new SubmissionHistory(failed: true);
        }

        return history;
    }

    private SubmissionHistory(bool failed)
    {
        _loadFailed = failed;
    }

    /// <summary>这张发票在历史里最近一次出现的位置；没出现过返回 null。</summary>
    public HistoryMatch? FindLatest(string number)
    {
        var key = Normalize(number);
        return key.Length == 0 ? null : _index.GetValueOrDefault(key);
    }

    /// <summary>追加一次提交并落盘：整份重写 + 临时文件替换，写一半断电也不会损坏原文件。</summary>
    public void Append(SubmissionRecord record)
    {
        Add(record);

        lock (Gate)
        {
            if (_loadFailed)
            {
                // 坏文件挪开留证据（挪不动就算了，下一步整体覆盖）
                try { File.Move(FilePath, FilePath + ".bad", overwrite: true); }
                catch { }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            var tmp = FilePath + ".tmp";
            var json = JsonSerializer.Serialize(new HistoryFile { Submissions = _submissions }, SaveOptions);
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    private void Add(SubmissionRecord record)
    {
        if (record.Invoices == null) record.Invoices = [];
        _submissions.Add(record);

        foreach (var inv in record.Invoices)
        {
            var key = Normalize(inv.Number);
            if (key.Length == 0) continue;

            // 索引只留「最近一次」：时间更晚的覆盖旧值；
            // 时间相同以靠后的记录为准（后写的更新），时钟回拨时不拿旧记录覆盖更晚的那次。
            if (_index.TryGetValue(key, out var old) && old.Time > record.Time) continue;
            _index[key] = new HistoryMatch(record.Time, record.Folder);
        }
    }

    /// <summary>发票号归一：去掉所有空白 + 大写，把 AI / 正则给出的格式差异都吃掉。</summary>
    private static string Normalize(string? number)
        => string.IsNullOrEmpty(number) ? "" : Rx.Replace(number, @"\s+", "").ToUpperInvariant();

    /// <summary>落盘结构：version 留迁移余地，以后字段变了还能读老文件。</summary>
    private sealed class HistoryFile
    {
        public int Version { get; set; } = 1;

        public List<SubmissionRecord> Submissions { get; set; } = [];
    }
}
