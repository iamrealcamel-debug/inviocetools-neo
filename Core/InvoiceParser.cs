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
        var allNumbers = Regex.Matches(text, @"(?:发票号码|发票号|票据号|客票号|发票代码)\s*[：:]?\s*(\d{8,25})")
            .Select(m => m.Groups[1].Value).Distinct().ToList();

        if (allNumbers.Count == 0)
        {
            // 宽泛模式：找 20 位数字，但排除「银行账号 / 开户行 / 账号」后面的数字
            var broad = new List<string>();
            foreach (Match m in Regex.Matches(text, @"(?<!\d)(\d{20})(?!\d)"))
            {
                // 看匹配位置前 30 个字符里有没有「银行」「账号」「开户」，有就是银行账号
                int start = Math.Max(0, m.Index - 30);
                string context = text.Substring(start, m.Index - start);
                if (context.Contains("银行") || context.Contains("账号") || context.Contains("开户"))
                    continue;   // 银行账号，跳过
                broad.Add(m.Groups[1].Value);
            }
            allNumbers = broad.Distinct().ToList();
        }

        if (allNumbers.Count > 1)
            return ParseResult.Fail(ParseStatus.MultiNumber, $"检测到 {allNumbers.Count} 个发票号码，疑似汇总表");

        if (text.Contains("汇总") || text.Contains("统计表") || text.Contains("明细表"))
        {
            var amounts = Regex.Matches(text, @"\d+\.\d{2}").Count;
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
        if (Regex.IsMatch(text, @"发票号码\s*[：:]?\s*\d{8,25}")) score += 3;
        if (Regex.IsMatch(text, @"\*[^\r\n*]{2,20}\*")) score += 2;
        if (Regex.IsMatch(text, @"价税合计|小\s*写")) score += 1;
        if (Regex.IsMatch(text, @"开票日期")) score += 1;
        if (Regex.IsMatch(text, @"购买方")) score += 1;
        if (Regex.IsMatch(text, @"销售方|开票单位")) score += 1;
        if (Regex.IsMatch(text, @"统一社会信用代码|纳税人识别号")) score += 1;
        if (Regex.IsMatch(text, @"税率|税额")) score += 1;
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
            var m = Regex.Match(text, p);
            if (m.Success) return m.Groups[1].Value;
        }
        if (text.Contains("发票") || text.Contains("电子发票"))
        {
            var m = Regex.Match(text, @"(?<!\d)(\d{20})(?!\d)");
            if (m.Success) return m.Groups[1].Value;
        }
        return null;
    }

    // ==================== 本地正则解析 ====================
    private static Invoice? ParseWithRegex(string text, string path)
    {
        string compact = Regex.Replace(text, @"\s+", "");
        var inv = new Invoice { FilePath = path };

        var num = ExtractInvoiceNumber(text);
        if (string.IsNullOrEmpty(num)) return null;
        inv.Number = num;

        var m = Regex.Match(compact, @"开票日期[：:]?(\d{4})年(\d{1,2})月(\d{1,2})日");
        if (!m.Success) m = Regex.Match(compact, @"开票日期[：:]?(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})");
        if (!m.Success) m = Regex.Match(compact, @"(\d{4})年(\d{1,2})月(\d{1,2})日");
        if (!m.Success) m = Regex.Match(compact, @"(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})");
        inv.Date = m.Success
            ? new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))
            : DateTime.Today;

        var bn = Regex.Match(text, @"购买方信息[\s\S]{0,1000}?名称\s*[：:]?\s*([^\r\n]+)");
        if (bn.Success) inv.BuyerName = CleanName(bn.Groups[1].Value);
        if (string.IsNullOrEmpty(inv.BuyerName) || IsHeaderText(inv.BuyerName))
        {
            foreach (Match mm in Regex.Matches(text, @"名称\s*[：:]?\s*([^\r\n]+)"))
            {
                string v = CleanName(mm.Groups[1].Value);
                if (v.Length > 0 && !IsHeaderText(v)) { inv.BuyerName = v; break; }
            }
        }

        var sn = Regex.Match(text, @"销售方信息[\s\S]{0,1000}?名称\s*[：:]?\s*([^\r\n]+)");
        if (sn.Success) inv.SellerName = CleanName(sn.Groups[1].Value);
        if (string.IsNullOrEmpty(inv.SellerName) || IsHeaderText(inv.SellerName))
        {
            foreach (Match mm in Regex.Matches(text, @"名称\s*[：:]?\s*([^\r\n]+)"))
            {
                string v = CleanName(mm.Groups[1].Value);
                if (v.Length > 0 && !IsHeaderText(v) && v != inv.BuyerName) { inv.SellerName = v; break; }
            }
        }

        var bt = Regex.Match(text, @"购买方信息[\s\S]{0,1000}?(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
        if (bt.Success) inv.BuyerTaxId = bt.Groups[1].Value.ToUpperInvariant();
        if (string.IsNullOrEmpty(inv.BuyerTaxId))
        {
            var bt2 = Regex.Match(text, @"(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
            if (bt2.Success) inv.BuyerTaxId = bt2.Groups[1].Value.ToUpperInvariant();
        }

        var st = Regex.Match(text, @"销售方信息[\s\S]{0,1000}?(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})");
        if (st.Success) inv.SellerTaxId = st.Groups[1].Value.ToUpperInvariant();
        if (string.IsNullOrEmpty(inv.SellerTaxId) || inv.SellerTaxId == inv.BuyerTaxId)
        {
            foreach (Match mm in Regex.Matches(text, @"(?:统一社会信用代码|纳税人识别号)[\s\S]{0,30}?[：:]\s*([0-9A-Za-z]{15,20})"))
            {
                string v = mm.Groups[1].Value.ToUpperInvariant();
                if (v != inv.BuyerTaxId) { inv.SellerTaxId = v; break; }
            }
        }

        decimal rate = 0.06m;
        if (Regex.IsMatch(text, @"不征税|免税|零税率"))
        {
            rate = 0m;
        }
        else
        {
            var rm = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*%");
            if (rm.Success) rate = ParseDec(rm.Groups[1].Value) / 100m;
        }

        decimal total = 0;
        // ① 先认标签：「小写」「价税合计」（价税合计常写成「价税合计（大写）… （小写）¥100.00」）
        var tm = Regex.Match(text, @"(?:小\s*写|价税合计)[^\d]{0,40}?[¥￥]?\s*(\d[\d,]*(?:\.\d{1,2})?)");
        if (tm.Success) total = ParseDec(tm.Groups[1].Value);

        // ② 标签找不到时，只认带 ¥/￥ 前缀的金额，并取**最后一个**——
        //    票面上的「价税合计」通常排在最后；取「全文最大金额」会把单价、
        //    不含税金额甚至大写数字旁的数值误当合计（例如单价 5000、合计 3800 的票）。
        if (total == 0)
        {
            var money = Regex.Matches(text, @"[¥￥]\s*(\d[\d,]*(?:\.\d{1,2}))");
            if (money.Count > 0) total = ParseDec(money[^1].Groups[1].Value);
        }

        // ③ 仍然拿不到合计金额：宁可判为「未提取到有效发票」，也不猜一个数字进汇总表。
        if (total <= 0)
            return null;

        decimal amount = 0, tax = 0;
        if (total > 0 && rate > 0)
        {
            amount = Math.Round(total / (1 + rate), 2, MidpointRounding.AwayFromZero);
            tax = total - amount;
        }
        else if (total > 0 && rate == 0)
        {
            // 不征税/免税：全额计入不含税金额，税额为 0
            amount = total;
            tax = 0;
        }

        inv.Total = total;
        inv.Amount = amount;
        inv.Tax = tax;
        inv.Rate = rate;

        var segs = new List<string>();
        foreach (Match mm in Regex.Matches(text, @"\*([^*\r\n]+)"))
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
                    var pax = Regex.Match(text, @"乘机人\s*[：:]\s*([^\s；;，,、\r\n]+)");
                    var fl = Regex.Match(text, @"航班\s*[：:]\s*([^\s；;，,、\r\n]+)");
                    var fno = Regex.Match(text, @"航班号\s*[：:]\s*([A-Za-z0-9]+)");
                    var dep = Regex.Match(text, @"起飞时间\s*[：:]\s*([0-9]{4}-[0-9]{2}-[0-9]{2})");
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
                    var pol = Regex.Match(text, @"保单号\s*[：:]\s*([A-Za-z0-9]+)");
                    if (pol.Success) policy = pol.Groups[1].Value;
                    else
                    {
                        int ri = text.IndexOf("备注", StringComparison.Ordinal);
                        if (ri >= 0)
                        {
                            string tail = text.Substring(ri, Math.Min(200, text.Length - ri));
                            var pm = Regex.Match(tail, @"([0-9A-Za-z]{15,25})");
                            if (pm.Success) policy = pm.Groups[1].Value;
                        }
                    }
                    string nm = segs.Count > 1 ? segs[1] : inv.ItemName;
                    return policy.Length > 0 ? $"{nm}，保单{policy}" : nm;
                }
            case "住宿费":
                {
                    var stay = Regex.Match(text, @"(\d{1,2}月\d{1,2}日\s*[-—~至]\s*\d{1,2}月\d{1,2}日[^\r\n]*)");
                    string d = stay.Success ? stay.Groups[1].Value : "";
                    d = Regex.Replace(d, @"[，,]\s*共计[^\r\n，,。]*", "");
                    return d.Trim();
                }
            default:
                {
                    var pax = Regex.Match(text, @"乘机人\s*[：:]\s*([^\s；;，,、\r\n]+)");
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
        if (src.Contains("过路费") || src.Contains("通行费")) return "过路费";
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
            || v.Contains("税率") || v.Contains("税额") || v.Contains("合计");
    }
}
