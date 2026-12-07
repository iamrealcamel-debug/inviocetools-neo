// Core/ComplianceChecker.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== ComplianceChecker.cs ====================

/// <summary>
/// 费用合规检查（可选项，勾选后才执行）：对住宿费发票按地区标准核减。
/// 北京 / 上海 / 广州 / 深圳 / 三亚：300 元/晚；其他所有地区：200 元/晚。
/// 超出标准的部分不计入报销：住宿那一行的金额直接截取到「标准 × 晚数」，
/// 分类小计、合计和封面总额都按截取后的值计算；核减额另记在
/// <see cref="Invoice.Deducted"/> 上，仅供表尾「共核减 ¥X」那句话使用。
///
/// 【晚数怎么定】多晚住宿是常态、单晚不会低于 ¥180，据此三条规则：
///   ① 票面 / 备注明确写了天数（共N晚、入住天数、N天M晚、入住-离店日期、间夜、间数）
///      → 以票面为准；但推算出的天数必须落在 1~30 天。
///      日期线索另行处理（<see cref="TryNightsFromDates"/>）：离店早于入住时不盲目补年，
///      而是先按「跨年」解释、再按「两列顺序被抽反」解释，都得不出 1~30 天才整条丢弃。
///   ② 但票面线索把单晚摊到 ¥180 以下就不可信——旅行社行程单里「3天2晚」、
///      「10月8日-10月10日」这类字样的数字经常不是本张发票的真实晚数。
///      例如 ¥243.49 按 2 晚 = ¥121.75/晚，现实中不存在，忽略该线索；
///   ③ 票面没写、或线索被 ② 否决 → 按总额推断：在「单晚 ≥ ¥180」的可行晚数里，
///      取单晚金额最接近每晚标准的那个（总价约等于 200/300 的整数倍时自然落在
///      多晚上：¥598 → 3 晚、¥376 → 2 晚；¥243.49 → 1 晚，超标准照常核减）。
/// </summary>
public static class ComplianceChecker
{
    /// <summary>一线城市名单（住宿标准 300 元/晚）。</summary>
    private static readonly string[] TierOneCities = ["北京", "上海", "广州", "深圳", "三亚"];

    public const decimal TierOneStandard = 300m;

    public const decimal OtherStandard = 200m;

    /// <summary>
    /// 单晚住宿发票的金额下限参考（元/晚）。按实际报销水平：单张住宿发票不会低于 180 元。
    /// 任何把单晚摊到 ¥180 以下的晚数解释都不真实，直接排除——
    /// 例如 ¥243.49 若按 2 晚算单晚仅 ¥121.75，明显不现实，只能是 1 晚（超标准照常核减）。
    /// </summary>
    public const decimal MinNightlyRate = 180m;

    /// <summary>一次住宿的合理晚数上限（超过就视为日期/文本解析错误，不再采信）。</summary>
    public const int MaxReasonableNights = 30;

    /// <summary>对整批发票做合规核减（只动住宿费；直接改写金额，超标部分丢弃）。</summary>
    public static void Apply(IReadOnlyList<Invoice> invoices, ILogSink? log = null)
    {
        int hotelCount = 0, overCount = 0;
        decimal deducted = 0m;

        foreach (var inv in invoices)
        {
            if (inv.Category != "住宿费") continue;
            hotelCount++;

            bool tierOne = IsTierOne(inv);
            decimal std = tierOne ? TierOneStandard : OtherStandard;
            string region = tierOne ? "北京/上海/广州/深圳/三亚" : "其他地区";

            int nights = ParseNights(inv, std, out string nightsSource);
            inv.StayNights = nights;
            inv.NightlyStandard = std;

            decimal cap = std * nights;
            if (inv.Total <= cap)
            {
                inv.Deducted = 0m;
                log?.Info($"      [费用合规] {inv.SellerName}：{region}标准 ¥{std}/晚 × {nights}晚"
                        + $"（{nightsSource}）= 上限 ¥{cap:#,##0.00}，实际 ¥{inv.Total:#,##0.00}，未超标");
                continue;
            }

            // 超标：行内直接截取到「标准 × 晚数」的额度，汇总表（分类小计、合计、封面）
            // 用的都是截取后的金额，超标部分不进表。
            // 核减额另记在 Deducted 上，仅用于表尾那句「共核减 ¥X」的说明。
            decimal actual = inv.Total;
            decimal excess = actual - cap;
            inv.Deducted = excess;

            // 把这一行整体截到上限：价税合计 = 标准 × 晚数，金额 = 上限 − 税额。
            // 正常住宿票税额远小于上限；极端情况（税额本身就超过上限）就整行压到上限、金额记 0，
            // 保证「金额 + 税额 = 价税合计 ≤ 标准」这个恒等式不被破坏。
            if (inv.Tax >= cap)
            {
                inv.Amount = 0m;
                inv.Tax = cap;
            }
            else
            {
                inv.Amount = cap - inv.Tax;
            }
            inv.Total = inv.Amount + inv.Tax;

            overCount++;
            deducted += excess;
            log?.Warn($"      [费用合规] ⚠ 超标核减：{inv.SellerName}（{region}标准 ¥{std}/晚 × {nights}晚"
                    + $"（{nightsSource}）= 上限 ¥{cap:#,##0.00}，票面 ¥{actual:#,##0.00}），"
                    + $"超出 ¥{excess:#,##0.00} 不计入，按 ¥{inv.Total:#,##0.00} 入表");
        }

        if (hotelCount == 0)
        {
            log?.Info("      本次没有住宿费发票，未做合规核减。");
            return;
        }

        log?.Success($"      住宿费共 {hotelCount} 张：超标 {overCount} 张，共核减 ¥{deducted:#,##0.00}");
    }

    /// <summary>判断住宿发票是否落在一线城市（标准 300 元/晚）。</summary>
    private static bool IsTierOne(Invoice inv)
    {
        // 酒店名几乎都带城市（如「上海锦江国际酒店」），优先看销方名称，
        // 其次看入住日期描述；**不**扫全文——全文里有购买方（本公司）地址，
        // 在外地住店也会被误判成一线城市。
        if (!string.IsNullOrEmpty(inv.SellerName) && TierOneCities.Any(c => inv.SellerName.Contains(c)))
            return true;
        if (!string.IsNullOrEmpty(inv.Description) && TierOneCities.Any(c => inv.Description.Contains(c)))
            return true;
        return false;
    }

    /// <summary>
    /// 识别住宿晚数：
    /// ① 票面 / 备注明确天数（共N晚、入住天数、N天M晚、入住-离店日期、间夜、间数）——
    ///    但推算出的天数必须落在 1~30 天、单晚不低于 ¥180 才采信（摊得太碎的线索不可信）；
    ///    **不校验「单晚高于标准」**——明示天数的超标住宿正是要核减的对象；
    /// ② 票面没写、或被 ① 否决 → 按总额推断（¥594→3晚、¥376→2晚、¥243.49→1晚）；
    /// ③ 兜底 1 晚。
    /// </summary>
    private static int ParseNights(Invoice inv, decimal std, out string source)
    {
        string text = string.IsNullOrEmpty(inv.RawText)
            ? inv.Description
            : inv.RawText + "\n" + inv.Description;

        // ---- ① 票面 / 备注明确天数：天数和单晚下限都要过校验才采信 ----
        string? rejected = null;
        foreach (var (n, label) in StatedNightCandidates(text))
        {
            // 兜底区间校验：日期线索已在上游按「跨年 / 两列抽反」规则过滤，走到这里
            // 只剩文本里的离谱数字（如「共 45 晚」「间夜 60」），不采信。
            // 日期类线索静默跳过，不在日志里印一个让人困惑的天数。
            if (n < 1 || n > MaxReasonableNights)
            {
                if (!label.Contains("日期"))
                    rejected ??= $"票面「{label}」推算出 {n} 天，不合理已忽略";
                continue;
            }

            if (n <= 1)
                return ClampNights(n, label, out source);

            if (inv.Total <= 0)   // 金额缺失时只能信票面
                return ClampNights(n, label, out source);

            decimal per = inv.Total / n;

            // 只校验下限：单晚摊到 ¥180 以下说明这条天数线索不可信（行程单常见）。
            // **不校验上限**——票面写了 3 晚、单晚 ¥500 正是「超标住宿」，
            // 交给 cap = 标准 × 晚数 去核减；若在这里否掉线索转而按金额反推，
            // 反而会把 ¥1500/3晚 猜成 8 晚、判定成未超标，导致漏核减。
            if (per >= MinNightlyRate)
                return ClampNights(n, label, out source);

            rejected ??= $"票面「{n}晚」单晚仅 ¥{per:#,##0.00}（低于 ¥{MinNightlyRate:0}/晚下限）已忽略";
        }

        // ---- ② 按总额推断（核心）：优先取单晚不超标准的晚数 ----
        if (std > 0 && inv.Total > 0)
        {
            int n = MoneyNights(inv.Total, std, out decimal per);
            string label = $"按总额 ¥{inv.Total:#,##0.00} 推算 {n} 晚（单晚 ¥{per:#,##0.00}）";
            if (rejected != null) label += "；" + rejected;
            return ClampNights(n, label, out source);
        }

        // ---- ③ 兜底：金额信息缺失、票面也没写 ----
        source = rejected ?? "票面未注明天数，按 1 晚计";
        return 1;
    }

     /// <summary>
    /// 按总额推算晚数，候选是「单晚 ≥ ¥180」的晚数（1~30）：
    ///   · 存在单晚「不超标准」的候选时（¥594→3晚=198/晚、¥376→2晚=188/晚），
    ///     在其中取单晚最接近标准的那个——总价约等于 200/300 整数倍时自然落在多晚上；
    ///   · 都落不进去（¥243.49、¥420）才取单晚最接近标准的，此时单晚超标准的
    ///     部分照常核减（243.49→1晚→核减43.49；420→2晚→核减20）。
    /// </summary>
    private static int MoneyNights(decimal total, decimal std, out decimal perNight)
    {
        var feasible = new List<int>();
        for (int k = 1; k <= MaxReasonableNights; k++)
        {
            if (total / k < MinNightlyRate) break;
            feasible.Add(k);
        }
        if (feasible.Count == 0) { perNight = total; return 1; }

        // 优先「单晚不超标准」的解释；没有才退回全部候选
        var inWindow = feasible.Where(k => total / k <= std).ToList();
        var pool = inWindow.Count > 0 ? inWindow : feasible;

        int best = pool[0];
        decimal bestPer = total / best, bestD = Math.Abs(bestPer - std);
        foreach (var k in pool)
        {
            decimal per = total / k;
            decimal d = Math.Abs(per - std);
            if (d < bestD) { bestD = d; best = k; bestPer = per; }
        }
        perNight = bestPer;
        return best;
    }
    /// <summary>票面 / 备注里的晚数线索，按可信度从高到低产出候选（可能 0 个）。</summary>
    private static IEnumerable<(int N, string Label)> StatedNightCandidates(string text)
    {
        // 1) 票面直接写「共2晚 / 计2晚 / 住3晚 / 连住2晚 / 入住3晚」
        var m = Regex.Match(text, @"(?:共|计|合计|连住|入住|住宿|住)\s*(\d{1,2})\s*晚");
        if (m.Success) yield return (int.Parse(m.Groups[1].Value), "票面注明N晚");

        // 2) 备注里的入住天数：「入住天数：3」「住宿晚数：3」「住店天数：3」
        m = Regex.Match(text, @"(?:入住|住宿|住店)(?:天数|晚数|日数)\s*[：:]?\s*(\d{1,2})");
        if (m.Success) yield return (int.Parse(m.Groups[1].Value), "备注注明入住天数");

        // 3) 「3天2晚 / 2晚3天」按晚数算
        m = Regex.Match(text, @"(\d{1,2})\s*[天日]\s*(\d{1,2})\s*晚");
        if (m.Success) yield return (int.Parse(m.Groups[2].Value), "票面「N天M晚」取晚数");

        m = Regex.Match(text, @"(\d{1,2})\s*晚\s*(\d{1,2})\s*[天日]");
        if (m.Success) yield return (int.Parse(m.Groups[1].Value), "票面「N晚M天」取晚数");

        // 4) 入住-离店日期区间（含「入住时间…离店/退房时间…」成对写法）
        m = Regex.Match(text,
              @"入住(?:日期|时间)?\s*[：:]?\s*(?:(\d{4})[-/.年])?(\d{1,2})[-/.月](\d{1,2})日?"
            + @"[\s\S]{0,40}?(?:离店|退房|离开)(?:日期|时间)?\s*[：:]?\s*(?:(\d{4})[-/.年])?(\d{1,2})[-/.月](\d{1,2})日?");
        if (m.Success)
        {
            int y1 = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 2000;
            int y2 = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : y1;
            if (TryDate(y1, m.Groups[2], m.Groups[3], out var s) && TryDate(y2, m.Groups[5], m.Groups[6], out var e)
                && TryNightsFromDates(s, e, out int dn))
                yield return (dn, "按入住-离店日期推算");
        }

        // 「10月1日-10月3日」/「2024/10/1 至 2024/10/3」
        var start = MatchDate(text, out var end);
        if (start != null && TryNightsFromDates(start.Value, end!.Value, out int dn2))
            yield return (dn2, "按入住-离店日期推算");

        // 5) 间夜（1 间夜 ≈ 1 晚）
        foreach (var (pat, label) in new[]
        {
            (@"(\d{1,2})\s*间夜", "按票面间夜数推算"),
            (@"间夜(?:数)?\s*[：:]?\s*(\d{1,2})", "按票面间夜数推算"),
        })
        {
            m = Regex.Match(text, pat);
            if (m.Success) yield return (int.Parse(m.Groups[1].Value), label);
        }

        // 6) 弱线索：间数 / 人数
        foreach (var (pat, label) in new[]
        {
            (@"房间数\s*[：:]?\s*(\d{1,2})", "按票面房间数推算"),
            (@"(\d{1,2})\s*间", "按票面间数推算"),
            (@"(?:入住|住宿)?人数\s*[：:]?\s*(\d{1,2})", "按票面人数推算"),
        })
        {
            m = Regex.Match(text, pat);
            if (m.Success) yield return (int.Parse(m.Groups[1].Value), label);
        }
    }

    /// <summary>
    /// 由「入住日期 + 离店日期」推住宿晚数。返回 false 表示这对日期不能用，
    /// 调用方应整条丢弃（改按金额推算），不要在日志里报一个离谱的天数。
    ///
    /// 三种情况：
    ///   · 离店晚于入住、间隔 1~30 天 → 直接用；
    ///   · 离店早于入住 → 先按跨年解释（12/30 → 次年 1/2，2 晚），
    ///     仍不行再按「两列被 PDF 抽反」解释（9/16 入住、9/17 离店被读反成 9/17 → 9/16，
    ///     对调后 1 晚）。以前这里是无条件 AddYears(1)，于是 1 天的住宿被算成 364 天；
    ///   · 间隔超过 30 天 → 不是一次住宿（或年份/月份串了），整条丢弃。
    /// </summary>
    private static bool TryNightsFromDates(DateTime checkIn, DateTime checkOut, out int nights)
    {
        nights = 0;
        int diff = (checkOut - checkIn).Days;

        if (diff >= 1 && diff <= MaxReasonableNights)
        {
            nights = diff;
            return true;
        }

        if (diff < 1)
        {
            // ① 真跨年：12 月入住、次年 1 月离店
            int crossYear = (checkOut.AddYears(1) - checkIn).Days;
            if (crossYear >= 1 && crossYear <= MaxReasonableNights)
            {
                nights = crossYear;
                return true;
            }

            // ② 两列顺序被抽反：把入住/离店对调
            int swapped = (checkIn - checkOut).Days;
            if (swapped >= 1 && swapped <= MaxReasonableNights)
            {
                nights = swapped;
                return true;
            }
        }

        return false;
    }

    private static int ClampNights(int n, string source, out string usedSource)
    {
        // 合理区间 1~30 晚：解析出 0 或负数按 1 晚，离谱大值多半是误读，按 30 晚封顶
        usedSource = n <= 0 || n > MaxReasonableNights ? source + "，晚数超出合理范围已修正" : source;
        return Math.Clamp(n <= 0 ? 1 : n, 1, MaxReasonableNights);
    }

    /// <summary>从文本里找入住-离店日期区间，返回入住日期（年份用 2000 占位，跨年自动补）。</summary>
    private static DateTime? MatchDate(string text, out DateTime? end)
    {
        end = null;

        // 「2024年10月1日-2024年10月3日」/「10月1日—10月3日」
        var m = Regex.Match(text, @"(?:(\d{4})[-/.年])?(\d{1,2})月(\d{1,2})日\s*[-—~至]+\s*(?:(\d{4})[-/.年])?(\d{1,2})月(\d{1,2})日");
        if (m.Success)
        {
            int y1 = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 2000;
            int y2 = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : y1;
            if (TryDate(y1, m.Groups[2], m.Groups[3], out var s) && TryDate(y2, m.Groups[5], m.Groups[6], out var e))
            {
                // 不在这里补年：跨年 / 两列抽反都交给 TryNightsFromDates 判断
                end = e;
                return s;
            }
        }

        // 「2024/10/1 - 2024/10/3」
        m = Regex.Match(text, @"(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})\s*[-—~至]+\s*(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})");
        if (m.Success)
        {
            if (TryDate(m.Groups[1], m.Groups[2], m.Groups[3], out var s) && TryDate(m.Groups[4], m.Groups[5], m.Groups[6], out var e))
            {
                // 不在这里补年：跨年 / 两列抽反都交给 TryNightsFromDates 判断
                end = e;
                return s;
            }
        }

        return null;
    }

    private static bool TryDate(int year, Group month, Group day, out DateTime d)
        => DateTime.TryParse($"{year}-{month.Value}-{day.Value}", out d);

    private static bool TryDate(Group year, Group month, Group day, out DateTime d)
        => DateTime.TryParse($"{year.Value}-{month.Value}-{day.Value}", out d);
}
//（注：内容由AI生成）
