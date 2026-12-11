// Core/InvoiceParser.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== InvoiceParser.cs ====================


/// <summary>
/// 发票识别：先看 AI 有没有结论，没有就用本地正则兜底。
/// 两条路径的判定标准保持一致——宁缺毋滥，识别不准的票不会进汇总表。
/// </summary>
public sealed class InvoiceParser
{
    private readonly AiClient? _ai;

    public InvoiceParser(AiClient? ai = null) => _ai = ai;

    public ParseResult Parse(string path)
    {
        string text;
        int pageCount;
        try
        {
            using var doc = PdfPigDoc.Open(path);
            pageCount = doc.NumberOfPages;
            var sb = new StringBuilder();
            foreach (var page in doc.GetPages())
            {
                sb.Append(page.Text);
                sb.Append('\n');
            }
            text = sb.ToString();
        }
        catch (Exception ex)
        {
            return ParseResult.Fail(ParseStatus.Error, $"PDF读取失败：{ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(text))
            return ParseResult.Fail(ParseStatus.Scanned, "无文字层，疑似扫描件/图片PDF，需先OCR");

        if (pageCount > 2)
            return ParseResult.Fail(ParseStatus.MultiNumber, $"文档共 {pageCount} 页，非单张发票，已跳过");

        // 发票号码提取：优先用「发票号码」标签精确定位；
        // 只有标签找不到时才退回「任何 20 位数字」，并排除银行账号附近的数字。
        var allNumbers = Rx.All(text, @"(?:发票号码|发票号|票据号|客票号|发票代码)\s*[：:]?\s*(\d{8,25})")
            .Select(m => m.Groups[1].Value).Distinct().ToList();

        if (allNumbers.Count == 0)
        {
            // 宽泛模式：找 20 位以上数字串，排除银行/账号/开户上下文与税号粘年串。
            var broad = new List<string>();
            foreach (Match m in Rx.All(text, @"(?<!\d)(\d{20,})"))
            {
                int start = Math.Max(0, m.Index - 30);
                string context = text.Substring(start, m.Index - start);
                if (context.Contains("银行") || context.Contains("账号") || context.Contains("开户"))
                    continue;

                string raw = m.Groups[1].Value;
                int afterLen = Math.Min(10, text.Length - m.Index - m.Length);
                string after = afterLen > 0 ? text.Substring(m.Index + m.Length, afterLen) : "";
                bool taxHead = raw.Length >= 22
                    && (raw.StartsWith("91") || raw.StartsWith("92") || raw.StartsWith("93") || raw.StartsWith("94"));
                if (taxHead && after.Contains("年"))
                    continue;

                broad.Add(raw.Length >= 20 ? raw[..20] : raw);
            }
            allNumbers = broad.Distinct().ToList();
        }

        if (allNumbers.Count > 1)
            return ParseResult.Fail(ParseStatus.MultiNumber, $"检测到 {allNumbers.Count} 个发票号码，疑似汇总表");

        if (text.Contains("汇总") || text.Contains("统计表") || text.Contains("明细表"))
        {
            var amounts = Rx.All(text, @"\d+\.\d{2}").Count;
            if (amounts >= 3)
                return ParseResult.Fail(ParseStatus.MultiNumber, "疑似汇总表/非单张发票");
        }

        int score = ScoreInvoice(text);

        if (_ai is { IsEnabled: true })
        {
            var ai = _ai.TryParse(text, path, out bool aiSaysInvoice);
            if (ai != null && ai.Number.Length > 0)
            {
                ai.RawText = text;

                // AI 明确判定「不是发票」时一律跳过：本地评分只能用来辅助判断
                // 「像不像发票」，不能反过来推翻模型对票据类型的判断，
                // 否则报销单、合同、汇总表只要有「发票号码/购买方/税率」几个字就会混进明细表。
                if (!aiSaysInvoice)
                    return ParseResult.Fail(ParseStatus.LowScore, "AI 判定该文件不是发票（is_invoice=false），已跳过");

                if (score >= 3)
                    return ParseResult.Success(ai);
                return ParseResult.Fail(ParseStatus.LowScore, $"AI 认为特征不足({score}分)");
            }
        }

        if (score < 5)
            return ParseResult.Fail(ParseStatus.LowScore, $"特征评分不足({score}分，需≥5)");

        var inv = ParseWithRegex(text, path);
        if (inv == null)
            return ParseResult.Fail(ParseStatus.NotInvoice, "未提取到有效发票信息");

        inv.RawText = text;
        return ParseResult.Success(inv);
    }

    // ==================== 特征评分 ====================
    private static int ScoreInvoice(string text)
    {
        int score = 0;
        if (Rx.Test(text, @"发票号码\s*[：:]?\s*\d{8,25}")) score += 3;
        if (Rx.Test(text, @"\*[^\r\n*]{2,20}\*")) score += 2;
        if (Rx.Test(text, @"价税合计|小\s*写")) score += 1;
        if (Rx.Test(text, @"开票日期")) score += 1;
        if (Rx.Test(text, @"购买方")) score += 1;
        if (Rx.Test(text, @"销售方|开票单位")) score += 1;
        if (Rx.Test(text, @"统一社会信用代码|纳税人识别号")) score += 1;
        if (Rx.Test(text, @"税率|税额")) score += 1;
        return score;
    }

    private static string? ExtractInvoiceNumber(string text)
    {
        var patterns = new[]
        {
            @"发票号码\s*[：:]?\s*(\d{8,25})",
            @"票据号\s*[：:]?\s*(\d{8,25})",
            @"客票号\s*[：:]?\s*(\d{8,25})",
            @"发票代码\s*[：:]?\s*(\d{10,25})",
            @"发票号\s*[：:]?\s*(\d{8,25})",
        };
        foreach (var p in patterns)
        {
            var m = Rx.First(text, p);
            if (m.Success) return m.Groups[1].Value;
        }
        if (text.Contains("发票") || text.Contains("电子发票"))
        {
            foreach (Match m in Rx.All(text, @"(?<!\d)(\d{20,})"))
            {
                int start = Math.Max(0, m.Index - 30);
                string context = text.Substring(start, m.Index - start);
                if (context.Contains("银行") || context.Contains("账号") || context.Contains("开户"))
                    continue;

                string raw = m.Groups[1].Value;
                int afterLen = Math.Min(10, text.Length - m.Index - m.Length);
                string after = afterLen > 0 ? text.Substring(m.Index + m.Length, afterLen) : "";

                // 企业税号(18 位, 91–94 开头)粘连年份形成的长串：前 18 位是税号且后随「年」，
                // 不是发票号，排除；真实发票号(20 位)即使粘连年份也保留，截前 20 位。
                bool taxHead = raw.Length >= 22
                    && (raw.StartsWith("91") || raw.StartsWith("92") || raw.StartsWith("93") || raw.StartsWith("94"));
                if (taxHead && after.Contains("年"))
                    continue;

                return raw.Length >= 20 ? raw[..20] : raw;
            }
        }
        return null;
    }

    // ==================== 本地正则解析 ====================
    private static Invoice? ParseWithRegex(string text, string path)
    {
        string compact = Rx.Replace(text, @"\s+", "");
        var inv = new Invoice { FilePath = path };

        var num = ExtractInvoiceNumber(text);
        if (string.IsNullOrEmpty(num)) return null;
        inv.Number = num;

        var m = Rx.First(compact, @"开票日期[：:]?(\d{4})年(\d{1,2})月(\d{1,2})日");
        if (!m.Success) m = Rx.First(compact, @"开票日期[：:]?(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})");
        if (!m.Success) m = Rx.First(compact, @"(\d{4})年(\d{1,2})月(\d{1,2})日");
        if (!m.Success) m = Rx.First(compact, @"(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})");
        inv.Date = m.Success
            ? new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))
            : DateTime.Today;

        var bn = Rx.First(text, @"购买方信息[\s\S]{0,1000}?名称\s*[：:]?\s*([^\r\n]+)");
        if (bn.Success) inv.BuyerName = CleanName(bn.Groups[1].Value);
        if (string.IsNullOrEmpty(inv.BuyerName) || IsHeaderText(inv.BuyerName))
        {
            foreach (Match mm in Rx.All(text, @"名称\s*[：:]?\s*([^\r\n]+)"))
            {
                string v = CleanName(mm.Groups[1].Value);
                if (v.Length > 0 && !IsHeaderText(v)) { inv.BuyerName = v; break; }
            }
        }

        var sn = Rx.First(text, @"销售方信息[\s\S]{0,1000}?名称\s*[：:]?\s*([^\r\n]+)");
        if (sn.Success) inv.SellerName = CleanName(sn.Groups[1].Value);
        if (string.IsNullOrEmpty(inv.SellerName) || IsHeaderText(inv.SellerName))
        {
            foreach (Match mm in Rx.All(text, @"名称\s*[：:]?\s*([^\r\n]+)"))
            {
                string v = CleanName(mm.Groups[1].Value);
                if (v.Length > 0 && !IsHeaderText(v) && v != inv.BuyerName) { inv.SellerName = v; break; }
            }
        }

        // 名称抽到表头串/碎片：置空并标记，汇总表单位列标注"待核"，不输出脏文本。
        if (!IsNameReliable(inv.SellerName)) { inv.SellerName = ""; inv.NameUnreliable = true; }
        if (!IsNameReliable(inv.BuyerName)) inv.BuyerName = "";

        var bt = Rx.First(text, @"购买方信息[\s\S]{0,1000}?(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
        if (bt.Success) inv.BuyerTaxId = bt.Groups[1].Value.ToUpperInvariant();
        if (string.IsNullOrEmpty(inv.BuyerTaxId))
        {
            var bt2 = Rx.First(text, @"(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
            if (bt2.Success) inv.BuyerTaxId = bt2.Groups[1].Value.ToUpperInvariant();
        }

        var st = Rx.First(text, @"销售方信息[\s\S]{0,1000}?(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
        if (st.Success) inv.SellerTaxId = st.Groups[1].Value.ToUpperInvariant();
        if (string.IsNullOrEmpty(inv.SellerTaxId) || inv.SellerTaxId == inv.BuyerTaxId)
        {
            foreach (Match mm in Rx.All(text, @"(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})"))
            {
                string v = mm.Groups[1].Value.ToUpperInvariant();
                if (v != inv.BuyerTaxId) { inv.SellerTaxId = v; break; }
            }
        }

        decimal rate = 0.06m;
        bool taxFree = Rx.Test(text, @"不征税|免税|零税率");
        if (taxFree)
        {
            rate = 0m;
        }
        else
        {
            // 只取 0–17 的合法百分比（发票常见 1/3/5/6/9/13/16/17%），
            // 避免在 PDF 粘连的数字串里把单价/金额/税额一并吞进税率。
            foreach (Match rm in Rx.All(text, @"(\d{1,2}(?:\.\d+)?)\s*%"))
            {
                var v = ParseDec(rm.Groups[1].Value);
                if (v is >= 0 and <= 17) { rate = v / 100m; break; }
            }
        }

        // 票面金额：只认带 ¥/￥ 锚点的数（兼容符号在前/在后），整数部分 ≤7 位、金额前非数字、小数后不紧跟数字；
        // 不含 ¥ 的脱敏行残留、多位小数单价、日期/时间戳整数都不纳入。
        var front = Rx.All(text, @"[¥￥]\s*(\d{1,7}(?:,\d{3})*\.\d{2})(?!\d)")
            .Select(m => ParseDec(m.Groups[1].Value));
        var back = Rx.All(text, @"(?<!\d)(\d{1,7}(?:,\d{3})*\.\d{2})\s*[¥￥]")
            .Select(m => ParseDec(m.Groups[1].Value));
        var money = front.Concat(back)
            .Where(v => v > 0 && v < 1_000_000m)
            .Distinct()
            .ToList();

        decimal total = 0, amount = 0, tax = 0;

        // 1) 优先在 ¥ 金额三元组里按 不含税金额+税额≈价税合计 校验确定 G/A/T；
        //    错位布局下「小写/价税合计」标签与数值分离，靠标签位置抓合计容易错。
        if (money.Count >= 3)
        {
            var sorted = money.OrderByDescending(v => v).ToList();
            var g = sorted[0];
            var a = sorted[1];
            var t = sorted[2];
            if (Math.Abs(a + t - g) <= 0.02m)
            {
                total = g;
                amount = a;
                tax = t;
            }
        }

        // 2) 三元组校验不过或不足：用「小写/价税合计」标签定位合计，兜底 money 最大值。
        if (total <= 0)
        {
            var tm = Rx.First(text, @"(?:小\s*写|价税合计)[^\d]{0,40}?[¥￥]?\s*(\d[\d,]*\.\d{2})");
            if (tm.Success) total = ParseDec(tm.Groups[1].Value);
            if (total <= 0 && money.Count > 0) total = money.Max();
        }

        // 3) 仍然拿不到合计金额：宁可判为「未提取到有效发票」，也不猜一个数字进汇总表。
        if (total <= 0)
            return null;

        // 4) 票面缺金额/税额时：剔除合计后剩余候选补金额/税额，校验不过再回退反推。
        if (amount <= 0 || tax <= 0)
        {
            var rest = money.Where(v => Math.Abs(v - total) > 0.001m).ToList();
            if (rest.Count >= 2)
            {
                var sorted = rest.OrderByDescending(v => v).ToList();
                amount = sorted[0];
                tax = sorted[1];
                if (Math.Abs(amount + tax - total) > 0.02m)
                    amount = tax = 0;
            }
            else if (rest.Count == 1)
            {
                // 票面只显式标了税额（金额列未带 ¥）：税额取该候选，金额=合计−税额。
                tax = rest[0];
                amount = total - tax;
            }
        }

        // 5) 票面缺金额/税额时，再按税率反推兜底。
        if (amount <= 0 || tax <= 0)
        {
            if (rate > 0)
            {
                amount = Math.Round(total / (1 + rate), 2, MidpointRounding.AwayFromZero);
                tax = total - amount;
            }
            else
            {
                // 不征税/免税：全额计入不含税金额，税额为 0
                amount = total;
                tax = 0;
            }
        }

        // 用合计与不含税金额反算校正税率，避免粘连串里抓出的失真百分比进入记录。
        if (amount > 0)
            rate = total > amount ? Math.Round((total - amount) / amount, 4, MidpointRounding.AwayFromZero) : 0m;

        inv.Total = total;
        inv.Amount = amount;
        inv.Tax = tax;
        inv.Rate = rate;

        var segs = new List<string>();
        foreach (Match mm in Rx.All(text, @"\*([^*\r\n]+)"))
        {
            string s = mm.Groups[1].Value;
            int di = FirstDigit(s);
            if (di >= 0) s = s[..di];
            s = s.Trim();
            if (s.Length > 0) segs.Add(s);
        }
        inv.ItemName = string.Join("*", segs);
        inv.Category = GuessCategory(text, inv.ItemName);

        inv.Description = BuildDescription(text, inv, segs);
        return inv;
    }

    private static string BuildDescription(string text, Invoice inv, List<string> segs)
    {
        switch (inv.Category)
        {
            case "机票款":
                {
                    var pax = Rx.First(text, @"乘机人\s*[：:]\s*([^\s；;，,、\r\n]+)");
                    var fl = Rx.First(text, @"航班\s*[：:]\s*([^\s；;，,、\r\n]+)");
                    var fno = Rx.First(text, @"航班号\s*[：:]\s*([A-Za-z0-9]+)");
                    var dep = Rx.First(text, @"起飞时间\s*[：:]\s*([0-9]{4}-[0-9]{2}-[0-9]{2})");
                    var parts = new List<string>();
                    if (fl.Success) parts.Add(fl.Groups[1].Value.Replace("-", "→"));
                    if (fno.Success) parts.Add("航班" + fno.Groups[1].Value);
                    if (dep.Success) parts.Add(dep.Groups[1].Value + "起飞");
                    if (pax.Success) parts.Add("乘机人：" + pax.Groups[1].Value);
                    return string.Join("，", parts);
                }
            case "保险费":
                {
                    string policy = "";
                    var pol = Rx.First(text, @"保单号\s*[：:]\s*([A-Za-z0-9]+)");
                    if (pol.Success) policy = pol.Groups[1].Value;
                    else
                    {
                        int ri = text.IndexOf("备注", StringComparison.Ordinal);
                        if (ri >= 0)
                        {
                            string tail = text.Substring(ri, Math.Min(200, text.Length - ri));
                            var pm = Rx.First(tail, @"([0-9A-Za-z]{15,25})");
                            if (pm.Success) policy = pm.Groups[1].Value;
                        }
                    }
                    string nm = segs.Count > 1 ? segs[1] : inv.ItemName;
                    return policy.Length > 0 ? $"{nm}，保单{policy}" : nm;
                }
            case "住宿费":
                {
                    var stay = Rx.First(text, @"(\d{1,2}月\d{1,2}日\s*[-—~至]\s*\d{1,2}月\d{1,2}日[^\r\n]*)");
                    string d = stay.Success ? stay.Groups[1].Value : "";
                    d = Rx.Replace(d, @"[，,]\s*共计[^\r\n，,。]*", "");
                    return d.Trim();
                }
            default:
                {
                    var pax = Rx.First(text, @"乘机人\s*[：:]\s*([^\s；;，,、\r\n]+)");
                    return pax.Success ? "乘机人：" + pax.Groups[1].Value : inv.ItemName;
                }
        }
    }

    private static string GuessCategory(string text, string itemName)
    {
        var src = text ?? "";
        if (src.Contains("机票款") || src.Contains("*机票") || src.Contains("航空运输")) return "机票款";
        if (src.Contains("住宿服务") || src.Contains("住宿")) return "住宿费";
        if (src.Contains("火车票") || src.Contains("铁路旅客") || src.Contains("高铁") || src.Contains("动车")) return "火车票";
        if (src.Contains("过路费") || src.Contains("通行费") || src.Contains("通行")) return "过路费";
        if (src.Contains("停车费") || src.Contains("停车")) return "停车费";
        if (src.Contains("加油") || src.Contains("成品油") || src.Contains("汽油") || src.Contains("柴油")) return "加油费";
        if (src.Contains("保险")) return "保险费";
        if (src.Contains("代订附加产品")) return "代理服务费";
        if (src.Contains("餐饮") || src.Contains("餐费") || src.Contains("食品")) return "餐饮费";
        if (src.Contains("快递") || src.Contains("物流")) return "快递费";
        if (src.Contains("培训")) return "培训费";
        if (src.Contains("会议")) return "会议费";
        if (!string.IsNullOrEmpty(itemName))
        {
            var parts = itemName.Split('*', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                var last = parts[^1].Trim();
                if (last.Length > 0 && !IsHeaderText(last)) return last;
            }
        }
        return "其他";
    }

    // ==================== 小工具 ====================
    private static int CutIndex(string s, params string[] keys)
    {
        int best = -1;
        foreach (var k in keys)
        {
            int i = s.IndexOf(k, StringComparison.Ordinal);
            if (i >= 0 && (best < 0 || i < best)) best = i;
        }
        return best;
    }

    private static int FirstDigit(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsDigit(s[i])) return i;
        return -1;
    }

    private static decimal ParseDec(string s)
        => decimal.TryParse(s.Replace(",", ""), out var v) ? v : 0m;

    private static string CleanName(string raw)
    {
        string v = raw.Trim();
        int cut = CutIndex(v, "统一社会信用代码", "纳税人识别号", "地址", "电话", "开户行", "账号");
        if (cut > 0) v = v[..cut];
        return v.Trim().Trim('*', ' ');
    }

    private static bool IsHeaderText(string v)
    {
        return v.Contains("项目名称") || v.Contains("规格型号") || v.Contains("单位")
            || v.Contains("数量") || v.Contains("单价") || v.Contains("金额")
            || v.Contains("税率") || v.Contains("征收率") || v.Contains("税额") || v.Contains("合计")
            || v.Contains("购买方信息") || v.Contains("销售方信息");
    }

    /// <summary>名称是否可靠：非空、非表头词、不含表头标签符号（冒号/星号/斜杠）。</summary>
    private static bool IsNameReliable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (IsHeaderText(name)) return false;
        if (name.Contains("：") || name.Contains(":") || name.Contains("*") || name.Contains("/")) return false;
        return true;
    }
}
