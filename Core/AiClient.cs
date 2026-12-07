// Core/AiClient.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== AiClient.cs ====================


/// <summary>
/// 一次 AI 调用的客户端：持有当前配置、累计 token、负责把模型回复解析成 <see cref="Invoice"/>。
/// 相比老版本的全局静态类，做成实例后并发解析时状态清晰，也方便单独测试。
/// </summary>
public sealed class AiClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    // 可选：想给客户内置一个 Key，就把 Key 用 Base64 编码后填到这里；留空 = 由用户自己填写。
    private const string BuiltInKeyBase64 = "c2stMjM1MjRmNGI1NjMwNDQ3ODgyOTJiMzA4NDEzZGYyZDE=";

    // 内置密钥只属于 DeepSeek：只有「服务商 = deepseek」且「接口地址确实是 DeepSeek 官方域名」时才能用。
    // 否则用户在设置里改选别家、或把接口地址换成第三方中转，程序会把内置 key 当 Bearer 令牌发给对方，
    // 等于把钥匙交给任意中转站。
    private const string BuiltInProviderId = "deepseek";
    private const string BuiltInApiHost = "api.deepseek.com";

    private readonly ILogSink _log;
    private readonly string _apiKey;
    private readonly string _apiBase;
    private readonly string _model;

    private long _promptTokens;
    private long _completionTokens;

    public AiClient(AiConfig config, ILogSink? log = null)
    {
        _log = log ?? NullLogSink.Instance;
        Config = config;
        _apiBase = config.ApiBase.TrimEnd('/');
        _model = config.Model;

        var key = config.ApiKey;
        Source = config.Source;

        if (string.IsNullOrEmpty(key))
        {
            if (CanUseBuiltInKey(config, _apiBase))
            {
                key = BuiltInKeyText();
                Source = "内置";
            }
            else if (HasBuiltInKey)
            {
                // 大部分「自定义 / 硅基流动 / 第三方中转」走到这里：内置 key 不外发，交给用户自己填。
                _log.Info($"[AI] 内置密钥仅限 DeepSeek 官方接口（{BuiltInApiHost}），"
                        + $"当前为 {ProviderName} / {_apiBase}，不使用内置密钥");
            }
        }

        _apiKey = key;

        if (!config.Enabled)
        {
            IsEnabled = false;
            _log.Info("[AI] 已在设置中关闭，将只使用本地正则识别");
        }
        else if (string.IsNullOrEmpty(_apiKey))
        {
            IsEnabled = false;
            _log.Info("[AI] 未配置 API Key，将只使用本地正则识别（可点「AI 设置」配置）");
        }
        else
        {
            IsEnabled = true;
            _log.Info($"[AI] 已启用：{ProviderName} / {_model}（密钥来自{Source}）");
        }
    }

    public AiConfig Config { get; }

    /// <summary>程序里是否预置了密钥（预置时客户不填也能用）。</summary>
    public static bool HasBuiltInKey => !string.IsNullOrWhiteSpace(BuiltInKeyBase64);

    /// <summary>
    /// 这份配置能不能吃内置密钥：必须同时满足
    /// ① 程序确实预置了密钥；② 服务商选的是 deepseek；
    /// ③ 接口地址是 https 且域名就是 api.deepseek.com（改了中转地址 / 别家服务商一律不给）。
    /// </summary>
    public static bool CanUseBuiltInKey(AiConfig? config, string? apiBase = null)
    {
        if (config == null) return false;
        return IsBuiltInTarget(config.Provider,
                               string.IsNullOrWhiteSpace(apiBase) ? config.ApiBase : apiBase);
    }

    /// <summary>Core 判断：服务商是 deepseek、地址是 https 且域名正好是 api.deepseek.com。</summary>
    private static bool IsBuiltInTarget(string? provider, string? apiBase)
    {
        if (!HasBuiltInKey) return false;
        if (!string.Equals(provider?.Trim(), BuiltInProviderId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(apiBase?.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps
            && string.Equals(uri.Host, BuiltInApiHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解码内置密钥；解码失败返回空串（当没有内置密钥处理）。</summary>
    private static string BuiltInKeyText()
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(BuiltInKeyBase64));
        }
        catch { return ""; }
    }

    public bool IsEnabled { get; }

    public string ProviderId => Config.Provider;

    public string ProviderName => AiProviders.Find(Config.Provider).ShortName;

    public string Model => _model;

    public string ApiBase => _apiBase;

    /// <summary>密钥来源：注册表 / config.txt / 内置。</summary>
    public string Source { get; }

    /// <summary>勾选后把发给模型的原文片段和模型原始回复打进日志，排查识别错误时用。</summary>
    public bool ShowDebugLog { get; set; }

    public long PromptTokens => Interlocked.Read(ref _promptTokens);

    public long CompletionTokens => Interlocked.Read(ref _completionTokens);

    /// <summary>按服务商指导价估算本次费用（元），仅为参考值。</summary>
    public decimal EstimateCost(long promptTokens, long completionTokens)
    {
        var price = AiProviders.Find(Config.Provider);
        return promptTokens / 1_000_000m * price.InputCostPerM
             + completionTokens / 1_000_000m * price.OutputCostPerM;
    }

    /// <summary>测试 接口地址 + 模型 + 密钥 是否可用（不计入 token 统计）。</summary>
    public static bool TestConnection(string apiBase, string model, string apiKey, out string message,
                                      string? provider = null)
    {
        message = "";
        try
        {
            if (string.IsNullOrWhiteSpace(apiKey) && IsBuiltInTarget(provider, apiBase))
                apiKey = BuiltInKeyText();

            var payload = new
            {
                model,
                messages = new[] { new { role = "user", content = "这是一次连通性测试，请只回复两个字：可用" } },
                temperature = 0.0,
                max_tokens = 16
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, apiBase.TrimEnd('/') + "/chat/completions");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Add("Authorization", "Bearer " + apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = Http.SendAsync(req).GetAwaiter().GetResult();
            var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            if (!resp.IsSuccessStatusCode)
            {
                message = $"HTTP {(int)resp.StatusCode}：{Shorten(body)}";
                return false;
            }

            var reply = ExtractContent(body);
            message = string.IsNullOrWhiteSpace(reply)
                ? "连接成功（接口可访问，但模型没有返回内容）"
                : $"连接成功，模型回复：{Shorten(reply)}";
            return true;
        }
        catch (Exception ex)
        {
            message = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>调用模型解析一页发票文本；失败返回 null，由调用方回退到本地正则。</summary>
    public Invoice? TryParse(string text, string filePath, out bool aiSaysInvoice)
    {
        aiSaysInvoice = false;
        if (!IsEnabled) return null;

        try
        {
            var prompt = BuildPrompt(text);

            if (ShowDebugLog)
            {
                // 只截取并展示发给 AI 的 PDF 原文（前 120 个字符），把换行压成空格
                string shortText = text.Length > 120 ? text[..120] + "..." : text;
                shortText = Regex.Replace(shortText, @"\s+", " ");
                _log.Info($"      [PDF原文] {shortText}");
            }

            var reply = CallApi(prompt);
            if (reply == null) return null;

            if (ShowDebugLog)
            {
                var singleLine = reply.Replace("\r", "").Replace("\n", " ").Trim();
                _log.Info($"      [AI 回复] {singleLine}");
            }

            var json = ExtractJson(reply);
            if (json == null) return null;

            return ParseJson(json, filePath, text, out aiSaysInvoice);
        }
        catch (Exception ex)
        {
            _log.Warn($"      [AI] 调用异常，回退正则：{ex.Message}");
            return null;
        }
    }

    private static string BuildPrompt(string text)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是发票信息提取助手。下面是发票 PDF 提取出的原始文本（可能顺序混乱）。");
        sb.AppendLine("请提取字段并以**严格的单行 JSON** 返回，不要任何解释、不要 Markdown 代码块。");
        sb.AppendLine("字段定义：");
        sb.AppendLine("- is_invoice: 布尔值。这段文本**是否是一张真实的发票**？如果只是报销单、合同、汇总表、请示等，请填 false");
        sb.AppendLine("- number: 发票号码（字符串，没有就空）");
        sb.AppendLine("- date: 开票日期（YYYY-MM-DD）");
        sb.AppendLine("- buyer_name: 购买方名称");
        sb.AppendLine("- buyer_tax_id: 购买方税号");
        sb.AppendLine("- seller_name: 销售方（开票单位）名称");
        sb.AppendLine("- seller_tax_id: 销售方税号");
        sb.AppendLine("- category: 根据发票项目名称和备注，给出简洁的中文费用类别。");
        sb.AppendLine("  示例：住宿费、机票款、火车票、高铁票、过路费、停车费、保险费、代理服务费、餐饮费、办公用品、加油费、培训费、会议费、快递费等。");
        sb.AppendLine("  如果项目名称有多个子项（例如「*生产生活服务*经纪代理服务*机票款」），取最具体的那个（例如「机票款」）。");
        sb.AppendLine("- amount: 不含税金额（数字）");
        sb.AppendLine("- tax: 税额（数字）");
        sb.AppendLine("- total: 价税合计（数字）");
        sb.AppendLine("- rate: 税率/征收率（字符串，原样抄票面，例如 \"不征税\"、\"免税\"、\"1%\"、\"6%\"、\"9%\"、\"13%\"；没有就填 \"\"）");
        sb.AppendLine("- description: 行程/入住/保单等备注（字符串，没有就空字符串）");
        sb.AppendLine("金额只取数字，不带 ¥ 或逗号；以票面价税合计（小写）为准。");
        sb.AppendLine("找不到的字符串字段填 \"\"，数字字段填 0。");
        sb.AppendLine("发票原文：");
        sb.AppendLine("<<<");
        sb.AppendLine(text.Length > 6000 ? text[..6000] : text);
        sb.AppendLine(">>>");
        return sb.ToString();
    }

    private string? CallApi(string prompt)
    {
        // 小米 MiMo 默认带「深度思考」：发票字段抽取这种任务全都慢在思考上，
        // 实测比 deepseek-chat 慢一个数量级。这里显式关掉思考，并把输出上限压到够用的量。
        // 其它服务商不加这些字段——不认识的参数有些网关会直接 400。
        var payload = new Dictionary<string, object>
        {
            ["model"] = _model,
            ["messages"] = new[] { new { role = "user", content = prompt } },
            ["temperature"] = 0.0,
        };
        if (ProviderId == "xiaomi")
        {
            payload["thinking"] = new { type = "disabled" };
            payload["max_completion_tokens"] = 1024;
        }

        var body = JsonSerializer.Serialize(payload);

        // 最多两次：网络抖动 / 服务端 429、5xx / 偶发超时都值得再试一次；
        // 401、403、400 这类是配置或参数问题，重试没意义，直接返回。
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, _apiBase + "/chat/completions");
                req.Headers.Add("Authorization", "Bearer " + _apiKey);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using var resp = Http.SendAsync(req).GetAwaiter().GetResult();
                var content = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                sw.Stop();

                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    _log.Warn($"      [AI] HTTP {code} 错误（{ProviderName}/{_model}，{sw.Elapsed.TotalSeconds:0.0}s）：{Shorten(content, 200)}");
                    if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                        _log.Warn("      [AI] 密钥无效或余额不足，请点「AI 设置」重新填写 API Key");

                    bool retryable = code == 429 || code >= 500;
                    if (!retryable || attempt == 2) return null;

                    _log.Info($"      [AI] 第 {attempt} 次失败，1 秒后重试…");
                    Thread.Sleep(1000);
                    continue;
                }

                using var doc = JsonDocument.Parse(content);

                if (doc.RootElement.TryGetProperty("usage", out var usage))
                {
                    if (usage.TryGetProperty("prompt_tokens", out var pt)) Interlocked.Add(ref _promptTokens, pt.GetInt64());
                    if (usage.TryGetProperty("completion_tokens", out var ct)) Interlocked.Add(ref _completionTokens, ct.GetInt64());
                }

                if (ShowDebugLog)
                    _log.Info($"      [AI] 耗时 {sw.Elapsed.TotalSeconds:0.0}s（{ProviderName}/{_model}）");

                return ExtractContent(content);
            }
            catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or IOException)
            {
                sw.Stop();
                _log.Warn($"      [AI] 请求失败（{ProviderName}/{_model}，{sw.Elapsed.TotalSeconds:0.0}s，第 {attempt} 次）："
                        + ex.GetBaseException().Message);
                if (attempt == 2) return null;

                _log.Info("      [AI] 1 秒后重试…");
                Thread.Sleep(1000);
            }
        }

        return null;
    }

    /// <summary>从 /chat/completions 响应里取 choices[0].message.content。</summary>
    private static string? ExtractContent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
                return null;
            var msg = choices[0].GetProperty("message");
            if (!msg.TryGetProperty("content", out var contentEl)) return null;
            return contentEl.GetString();
        }
        catch
        {
            return null;
        }
    }

    private static string Shorten(string? s, int max = 120)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string? ExtractJson(string reply)
    {
        int start = reply.IndexOf('{');
        int end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return reply.Substring(start, end - start + 1);
    }

    /// <summary>
    /// 解析票面税率/征收率：「不征税」「免税」→ 0；「6%」→ 0.06。
    /// 识别不出返回 -1（由调用方决定兜底策略）。
    /// </summary>
    private static decimal ParseRate(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return -1m;
        if (s.Contains("不征税") || s.Contains("不征") || s.Contains("免税") || s.Contains("零税率"))
            return 0m;
        var t = s.Replace("%", "").Replace("％", "").Trim();
        return decimal.TryParse(t, out var v) ? v / 100m : -1m;
    }

    private static Invoice? ParseJson(string json, string filePath, string rawText, out bool aiSaysInvoice)
    {
        aiSaysInvoice = false;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("is_invoice", out var isInvEl))
        {
            aiSaysInvoice = isInvEl.ValueKind == JsonValueKind.True
                || (isInvEl.ValueKind == JsonValueKind.String && isInvEl.GetString()?.ToLower() == "true");
        }

        var inv = new Invoice { FilePath = filePath };
        inv.Number = GetStr(root, "number");
        if (inv.Number.Length == 0) return null;

        var dateStr = GetStr(root, "date");
        inv.Date = DateTime.TryParse(dateStr, out var dt) ? dt : DateTime.Today;

        inv.BuyerName = GetStr(root, "buyer_name");
        inv.BuyerTaxId = GetStr(root, "buyer_tax_id").ToUpperInvariant();
        inv.SellerName = GetStr(root, "seller_name");
        inv.SellerTaxId = GetStr(root, "seller_tax_id").ToUpperInvariant();
        inv.Description = GetStr(root, "description");

        var cat = GetStr(root, "category").Trim().Trim('*', ' ', '，', '。', '、', ';', '；');
        if (cat.Length == 0) cat = "其他";
        inv.Category = cat;

        inv.Amount = GetDec(root, "amount");
        inv.Tax = GetDec(root, "tax");
        inv.Total = GetDec(root, "total");

        // ★ 校验：AI 返回的金额必须在原文中有对应数字，防止 7 读成 17 这类串位
        {
            string raw = rawText ?? "";
            if (raw.Length > 0 && inv.Total > 0)
            {
                string totalStr = inv.Total.ToString("0.00");
                if (!raw.Contains(totalStr))
                {
                    var tm = Regex.Match(raw, @"小\s*写[^\d]{0,40}?[¥￥]?\s*(\d[\d,]*(?:\.\d{1,2})?)");
                    if (tm.Success)
                    {
                        decimal fallback = decimal.TryParse(tm.Groups[1].Value.Replace(",", ""), out var fv) ? fv : 0m;
                        if (fallback > 0)
                        {
                            inv.Total = fallback;
                            inv.Amount = 0;
                            inv.Tax = 0;
                        }
                    }
                }
            }
        }

        decimal rateFromText = ParseRate(GetStr(root, "rate"));

        if (inv.Total > 0 && inv.Amount > 0 && inv.Tax > 0
            && Math.Abs(inv.Amount + inv.Tax - inv.Total) > 0.05m)
        {
            var r = inv.Amount > 0 ? inv.Tax / inv.Amount : 0.06m;
            inv.Amount = Math.Round(inv.Total / (1 + r), 2, MidpointRounding.AwayFromZero);
            inv.Tax = inv.Total - inv.Amount;
        }
        else if (inv.Total == 0 && inv.Amount + inv.Tax > 0)
        {
            inv.Total = inv.Amount + inv.Tax;
        }
        else if (inv.Total > 0 && inv.Amount == 0 && inv.Tax == 0)
        {
            // 不征税/免税 → 全额计入不含税、税额 0；
            // 识别不出税率也按不征税（不再默认 6%）。
            decimal r = rateFromText <= 0 ? 0m : rateFromText;
            inv.Amount = Math.Round(inv.Total / (1 + r), 2, MidpointRounding.AwayFromZero);
            inv.Tax = inv.Total - inv.Amount;
        }

        inv.Rate = inv.Amount > 0 && inv.Tax > 0
            ? Math.Round(inv.Tax / inv.Amount, 4)
            : (rateFromText >= 0 ? rateFromText : 0m);
        if (inv.BuyerName.Length == 0) inv.BuyerName = "（未知购买方）";
        if (inv.SellerName.Length == 0) inv.SellerName = "（未知销售方）";
        return inv;
    }

    private static string GetStr(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v)) return "";
        if (v.ValueKind == JsonValueKind.String) return (v.GetString() ?? "").Trim();
        if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        return "";
    }

    private static decimal GetDec(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v)) return 0m;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDecimal();
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString()?.Replace(",", "").Replace("¥", "").Replace("￥", "").Trim() ?? "";
            return decimal.TryParse(s, out var d) ? d : 0m;
        }
        return 0m;
    }
}
