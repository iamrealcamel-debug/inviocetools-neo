// Core/InvoiceBatchProcessor.cs —— 按功能从合并文件 Core.cs 拆分而来。
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Http;
using Microsoft.Win32;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using SkiaSharp;
using PdfPigDoc = UglyToad.PdfPig.PdfDocument;

namespace InvoiceTool.Core;

// ==================== InvoiceBatchProcessor.cs ====================


/// <summary>批量处理的进度快照。</summary>
public sealed class BatchProgress
{
    public int Completed { get; init; }

    public int Total { get; init; }

    public string FileName { get; init; } = "";

    public double Percent => Total <= 0 ? 0 : (double)Completed / Total;
}

/// <summary>一批发票的处理结果。</summary>
public sealed class BatchSummary
{
    public List<Invoice> Invoices { get; init; } = [];

    public int OkCount { get; set; }

    public int DuplicateCount { get; set; }

    public int NotInvoiceCount { get; set; }

    public int ScannedCount { get; set; }

    public int LowScoreCount { get; set; }

    public int MultiNumberCount { get; set; }

    public int ErrorCount { get; set; }

    public long PromptTokens { get; set; }

    public long CompletionTokens { get; set; }

    public decimal EstimatedCost { get; set; }

    public bool Canceled { get; set; }

    public long TotalTokens => PromptTokens + CompletionTokens;
}

/// <summary>
/// 把一个文件夹里的发票 PDF 并发解析、去重、计数。
/// 界面只需要关心进度和最终结果，不用自己写 Parallel.ForEach。
/// </summary>
public sealed class InvoiceBatchProcessor(ILogSink log, AiClient? ai = null)
{
    private readonly ILogSink _log = log;
    private readonly InvoiceParser _parser = new(ai);
    private readonly AiClient? _ai = ai;

    /// <summary>汇总文件名前缀，解析时用来跳过上一次生成的文件。</summary>
    public const string OutputPrefix = "发票汇总";

    /// <summary>启用 AI 时的并发上限。调低换成功率：单张请求慢，挤在一起更容易超时。</summary>
    private const int AiMaxConcurrency = 4;

    /// <summary>目录扫描结果：为什么要处理这些、跳过了哪些。</summary>
    public sealed class ScanResult
    {
        /// <summary>目录里全部 *.pdf。</summary>
        public IReadOnlyList<string> AllPdfFiles { get; init; } = [];

        /// <summary>本工具自己生成的汇总文件（会被跳过）。</summary>
        public IReadOnlyList<string> SkippedOutputFiles { get; init; } = [];

        /// <summary>实际待处理的文件。</summary>
        public IReadOnlyList<string> Files => AllPdfFiles
            .Where(f => !SkippedOutputFiles.Contains(f, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>列出目录里的 PDF，并区分「待处理」和「自己生成的汇总文件」。只要顶层目录。</summary>
    public ScanResult Scan(string folder)
    {
        var all = Directory.GetFiles(folder, "*.pdf", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var skipped = all
            .Where(f => IsOwnOutput(f))
            .ToList();

        return new ScanResult { AllPdfFiles = all, SkippedOutputFiles = skipped };
    }

    private static bool IsOwnOutput(string file)
        => Path.GetFileName(file).StartsWith(OutputPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>「A - 副本.pdf」「A (1).pdf」「A - Copy.pdf」这类副本后缀，只认表尾一段。
    /// 括号数字必须带前导空格才认——Windows 复制文件自动加的就是空格，避免把「发票(1)/发票(2)」这种正常的编号合并掉。</summary>
    private const string CopySuffixPattern =
        @"(?i:\s*[-_－—]?\s*(?:副本|拷贝|copy)|\s+[\(（]\d{1,2}[\)）])+\s*$";

    /// <summary>名字里是否带副本后缀（决定同名文件里留原件）。</summary>
    private static bool HasCopySuffix(string file)
        => Rx.Test(Path.GetFileNameWithoutExtension(file), CopySuffixPattern);

    /// <summary>把同名副本归一成同一把钥匙，用于调用 AI 之前的预去重。</summary>
    private static string NormalizeCopyName(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        stem = Rx.Replace(stem, CopySuffixPattern, "");
        return stem.Trim().ToLowerInvariant() + Path.GetExtension(file).ToLowerInvariant();
    }

    /// <summary>列出待处理的 PDF：只要顶层目录，按名字排序，跳过自己生成的汇总文件。</summary>
    public IReadOnlyList<string> FindPdfFiles(string folder) => Scan(folder).Files;

    public Task<BatchSummary> RunAsync(
        string folder,
        IProgress<BatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var files = FindPdfFiles(folder);
        return RunAsync(files, progress, cancellationToken);
    }

    public async Task<BatchSummary> RunAsync(
        IReadOnlyList<string> files,
        IProgress<BatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long startPrompt = _ai?.PromptTokens ?? 0;
        long startCompletion = _ai?.CompletionTokens ?? 0;

        var invoices = new List<Invoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gate = new object();
        var counters = new Counters();

        // 并发上限：走 AI 时压到 4——单张请求本来就要 3~10 秒，并发过高只会让每张更容易撞 90 秒超时、
        // 也更容易被服务端按 IP 限流。纯本地正则（不走网络）仍按 CPU 数×2，最高 6。
        int maxConcurrency = _ai != null
            ? Math.Clamp(Environment.ProcessorCount, 2, AiMaxConcurrency)
            : Math.Clamp(Environment.ProcessorCount * 2, 1, 6);
        bool canceled = false;

        // AI 之前先按文件名去掉「同名副本」：xxx - 副本.pdf / xxx(1).pdf / xxx - Copy.pdf
        // 与原件发票号必然相同，先花钱让 AI 识别再被号码去重是纯浪费，这里直接跳过。
        var uniqueFiles = new List<string>(files.Count);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        int copySkips = 0;
        // 同名副本里优先留原件（名字不带副本后缀的那个），副本一律丢弃。
        foreach (var file in files
                     .OrderBy(f => HasCopySuffix(f) ? 1 : 0)
                     .ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (seenNames.Add(NormalizeCopyName(file)))
            {
                uniqueFiles.Add(file);
                continue;
            }
            copySkips++;
            _log.Info($"  - 重复跳过（同名副本，未调 AI）：{Path.GetFileName(file)}");
        }
        counters.Duplicate += copySkips;

        await Task.Run(() =>
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = maxConcurrency,
                CancellationToken = cancellationToken,
            };

            try
            {
                Parallel.ForEach(uniqueFiles, options, file => ProcessOne(file));
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
        }, CancellationToken.None).ConfigureAwait(false);

        void ProcessOne(string file)
        {
            var name = Path.GetFileName(file);
            try
            {
                var result = _parser.Parse(file);
                switch (result.Status)
                {
                    case ParseStatus.Ok:
                        {
                            var inv = result.Invoice!;
                            bool fresh;
                            lock (gate) fresh = seen.Add(inv.Number);

                            if (!fresh)
                            {
                                Interlocked.Increment(ref counters.Duplicate);
                                _log.Info($"  - 重复跳过：{name}");
                            }
                            else
                            {
                                lock (gate) invoices.Add(inv);
                                Interlocked.Increment(ref counters.Ok);
                                // 三行成组写：并发下逐行输出会被别的文件插队，读起来像是同一张票被处理了两次。
                                lock (gate)
                                {
                                    _log.Success($"  ✓ {name}");
                                    _log.Info($"      [{inv.Category}] 发票号 {inv.Number}  开票单位「{inv.SellerName}」");
                                    _log.Info($"      金额 {inv.Amount:0.00}  税额 {inv.Tax:0.00}  价税合计 {inv.Total:0.00}");
                                }
                            }
                            break;
                        }

                    case ParseStatus.Scanned:
                        Interlocked.Increment(ref counters.Scanned);
                        _log.Warn($"  ⚠ {name}  → 疑似扫描件：{result.Message}");
                        break;

                    case ParseStatus.MultiNumber:
                        Interlocked.Increment(ref counters.MultiNumber);
                        _log.Warn($"  ⚠ {name}  → {result.Message}");
                        break;

                    case ParseStatus.LowScore:
                        Interlocked.Increment(ref counters.LowScore);
                        _log.Info($"  - 跳过（特征不足）：{name}  → {result.Message}");
                        break;

                    case ParseStatus.NotInvoice:
                        Interlocked.Increment(ref counters.NotInvoice);
                        _log.Info($"  - 跳过（非发票）：{name}");
                        break;

                    default:
                        Interlocked.Increment(ref counters.Error);
                        _log.Error($"  ✗ {name}  → {result.Message}");
                        break;
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref counters.Error);
                _log.Error($"  ✗ {name}  解析失败：{ex.Message}");
            }

            int done = Interlocked.Increment(ref counters.Completed);
            progress?.Report(new BatchProgress { Completed = done, Total = files.Count, FileName = name });
        }

        var summary = new BatchSummary
        {
            Invoices = invoices,
            OkCount = counters.Ok,
            DuplicateCount = counters.Duplicate,
            NotInvoiceCount = counters.NotInvoice,
            ScannedCount = counters.Scanned,
            LowScoreCount = counters.LowScore,
            MultiNumberCount = counters.MultiNumber,
            ErrorCount = counters.Error,
            Canceled = canceled,
        };

        if (_ai != null)
        {
            summary.PromptTokens = _ai.PromptTokens - startPrompt;
            summary.CompletionTokens = _ai.CompletionTokens - startCompletion;
            summary.EstimatedCost = _ai.EstimateCost(summary.PromptTokens, summary.CompletionTokens);
        }

        return summary;
    }

    private sealed class Counters
    {
        public int Ok;
        public int Duplicate;
        public int NotInvoice;
        public int Scanned;
        public int LowScore;
        public int MultiNumber;
        public int Error;
        public int Completed;
    }
}
