// Core/Rx.cs —— 带超时保护的正则静态调用封装
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace InvoiceTool.Core;

/// <summary>
/// 带超时保护的正则封装。
/// 与 System.Text.RegularExpressions.Regex 的静态调用语义完全一致（同一模式仍走 Regex 内部缓存），
/// 唯一差别：单个模式超过 <see cref="Timeout"/> 未完成时抛出 RegexMatchTimeoutException，
/// 这里捕获后按「未匹配」降级——不中断整张发票的其余字段解析。
/// </summary>
internal static class Rx
{
    /// <summary>单次匹配的超时上限。发票文本通常几百到几千字，200ms 足够，只有病态回溯才会撞到。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    /// <summary>超时提示的落点，由 MainViewModel 在启动批量处理前注入一次；未注入则静默。</summary>
    public static ILogSink Sink { get; set; } = NullLogSink.Instance;

    private static readonly object WarnLock = new();
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    /// <summary>等价于 Regex.IsMatch(input, pattern)。超时 → false。</summary>
    public static bool Test(string input, string pattern)
    {
        if (string.IsNullOrEmpty(input)) return false;
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.None, Timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "IsMatch");
            return false;
        }
    }

    /// <summary>等价于 Regex.Match(input, pattern)。超时 → Match.Empty（Success==false）。</summary>
    public static Match First(string input, string pattern)
    {
        if (string.IsNullOrEmpty(input)) return Match.Empty;
        try
        {
            return Regex.Match(input, pattern, RegexOptions.None, Timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "Match");
            return Match.Empty;
        }
    }

    /// <summary>
    /// 等价于 Regex.Matches(input, pattern)，但**立即物化**为只读列表。
    /// 必须物化：Regex.Matches 是惰性集合，回溯发生在 foreach/索引时，那样超时就跑到 try 外面去了。
    /// 超时 → 空集合。
    /// </summary>
    public static IReadOnlyList<Match> All(string input, string pattern)
    {
        if (string.IsNullOrEmpty(input)) return Array.Empty<Match>();
        try
        {
            var matches = Regex.Matches(input, pattern, RegexOptions.None, Timeout);
            var list = new List<Match>(matches.Count);
            foreach (Match m in matches) list.Add(m);
            return list;
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "Matches");
            return Array.Empty<Match>();
        }
    }

    /// <summary>等价于 Regex.Replace(input, pattern, replacement)。超时 → 原样返回 input。</summary>
    public static string Replace(string input, string pattern, string replacement)
    {
        if (string.IsNullOrEmpty(input)) return input ?? string.Empty;
        try
        {
            return Regex.Replace(input, pattern, replacement, RegexOptions.None, Timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "Replace");
            return input;
        }
    }

    /// <summary>等价于 Regex.Replace(input, pattern, evaluator)。超时 → 原样返回 input。</summary>
    public static string Replace(string input, string pattern, MatchEvaluator evaluator)
    {
        if (string.IsNullOrEmpty(input)) return input ?? string.Empty;
        try
        {
            return Regex.Replace(input, pattern, evaluator, RegexOptions.None, Timeout);
        }
        catch (RegexMatchTimeoutException)
        {
            WarnOnce(pattern, "Replace");
            return input;
        }
    }

    /// <summary>同一模式超时只提示一次，避免日志被同一模式刷屏。</summary>
    private static void WarnOnce(string pattern, string op)
    {
        bool first;
        lock (WarnLock)
        {
            first = Warned.Add(pattern);
        }
        if (!first) return;

        string shown = pattern.Length > 60 ? pattern[..60] + "…" : pattern;
        Sink.Warn($"[正则] {op} 超过 {Timeout.TotalMilliseconds:0}ms 已跳过（按未匹配处理）：{shown}");
    }
}
