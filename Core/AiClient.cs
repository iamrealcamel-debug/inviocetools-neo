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
    /// <summary>单次请求的超时。超时也会重试（成功率优先），重复计费的风险见 CallApi 里的成本说明。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    /// <summary>503 是服务端过载，等久一点再试；其它可重试错误 1 秒后即可。</summary>
    private static readonly TimeSpan RetryDelayBusy = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan RetryDelayDefault = TimeSpan.FromSeconds(1);

    /// <summary>超时 / 网络异常的重试间隔：第二次给久一点（第一次 2 秒，第二次 5 秒）。</summary>
    private static readonly TimeSpan RetryDelaySoftFail1 = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan RetryDelaySoftFail2 = TimeSpan.FromSeconds(5);

    /// <summary>同一张票最多尝试几次。策略取向：识别成功率优先于省那一点 token。</summary>
    private const int MaxAttempts = 3;

    private static readonly HttpClient Http = new() { Timeout = RequestTimeout };

    // 内置密钥位：留空 = 由用户自己在「AI 设置」里填。曾经在这里放过一个 DeepSeek key，
    // 仓库是 public 期间被外部扫走后盗刷，key 已作废删除，此处必须保持空串。
    private const string BuiltInKeyBase64 = "";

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
                shortText = Rx.Replace(shortText, @"\s+", " ");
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
        // 这段说明每次调用都要重发，是输入 token 的大头（实测单张输入 660 里约 400 是它）。
        // 字段名一个不能少，但示例、客套话、重复的「字符串/数字」说明都压掉了：
        // 原来 15 行 ≈ 1100 字符，现在 9 行 ≈ 480 字符，单张输入省 200+ token。
        var sb = new StringBuilder();
        sb.AppendLine("从下面发票原文里抽字段，只回一行 JSON，不要解释、不要 Markdown 代码块。文本顺序可能错乱。");
        sb.AppendLine("is_invoice: 布尔，是否真发票（报销单、合同、汇总表、请示都填 false）");
        // number / date 必须各占一行、带括号说明：A/B 实测（同一文件同一模型 temperature=0），
        // 挤成「number: 发票号码；date: …」一行两字段时，模型把「号码+年份」粘连的数字串
        // 偶发抄成 19 位，不同发票撞号后被查重当重复删掉；老措辞 6/6 全对。
        sb.AppendLine("- number: 发票号码（字符串，没有就空；长数字串常为20位，逐位完整照抄，勿截断或补位）");
        sb.AppendLine("- date: 开票日期（YYYY-MM-DD）");
        sb.AppendLine("buyer_name/buyer_tax_id: 购买方名称/税号；seller_name/seller_tax_id: 销售方名称/税号");
        sb.AppendLine("amount/tax/total: 不含税金额/税额/价税合计（只写数字，不带 ¥ 和逗号；total 取票面价税合计小写）");
        sb.AppendLine("rate: 税率或征收率，原样抄票面（如 \"13%\"、\"免税\"、\"不征税\"）");
        sb.AppendLine("description: 行程、入住等备注");
        sb.AppendLine("category: 中文费用类别（住宿费、机票款、过路费、加油费、餐饮费、办公用品等）；项目名含多个子项时取最具体的，如「*经纪代理服务*机票款」→「机票款」");
        sb.AppendLine("缺失的字符串填 \"\"，数字填 0。原文：");
        sb.AppendLine("<<<");
        sb.AppendLine(text.Length > 6000 ? text[..6000] : text);
        sb.AppendLine(">>>");
        return sb.ToString();
    }

    private string? CallApi(string prompt)
    {
        // 思考模式：两家都得关，原因不同。
        //   小米 MiMo 默认带「深度思考」，实测比 deepseek-chat 慢一个数量级；
        //   DeepSeek 官方文档写的是「思考模式默认 enabled、effort 默认 high」，推理 token 按输出价计费。
        // 发票字段抽取是确定性映射，不需要推理链，思考纯属多花输出侧的钱。
        // 其它服务商不加这些字段——不认识的参数有些网关会直接 400。
        var payload = new Dictionary<string, object>
        {
            ["model"] = _model,
            ["messages"] = new[] { new { role = "user", content = prompt } },
            ["temperature"] = 0.0,
        };
        if (ProviderId is "xiaomi" or "deepseek")
            payload["thinking"] = new { type = "disabled" };

        // 输出上限只有小米认这个参数名（MiMo 用 max_completion_tokens）；
        // DeepSeek 那边叫 max_tokens，别照抄，避免陌生字段被当参数错误。
        if (ProviderId == "xiaomi")
            payload["max_completion_tokens"] = 1024;

        var body = JsonSerializer.Serialize(payload);

        // 重试策略：**识别成功率优先**。本地正则的兜底质量很差（字段经常抽不全），
        // 所以宁可多花一点 token，也要尽量让这张票走完 AI；正则只在所有尝试都失败后兜底。
        //   503 / 429 / 其它 5xx → 服务端拒绝或过载，请求没被处理（503 只计输入 token），重试便宜；
        //   网络异常          → 请求基本没到服务端，重试便宜；
        //   超时              → 服务端可能已处理并计费，重试有重复扣费风险，但仍然重试（成功率优先）；
        //   401 / 403 / 400   → 配置或参数问题，重试没意义，直接返回。
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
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
                    if (!retryable || attempt == MaxAttempts) return null;

                    var wait = code == 503 ? RetryDelayBusy : RetryDelayDefault;
                    _log.Info($"      [AI] 第 {attempt} 次失败（HTTP {code}），{wait.TotalSeconds:0} 秒后重试…");
                    Thread.Sleep(wait);
                    continue;
                }

                using var doc = JsonDocument.Parse(content);

                long inTok = 0, outTok = 0, reasonTok = 0;
                if (doc.RootElement.TryGetProperty("usage", out var usage))
                {
                    if (usage.TryGetProperty("prompt_tokens", out var pt)) inTok = pt.GetInt64();
                    if (usage.TryGetProperty("completion_tokens", out var ct)) outTok = ct.GetInt64();
                    // 思考模型的思考 token 单独计（按输出价），这是判断「钱花在思考上」的唯一硬证据
                    if (usage.TryGetProperty("completion_tokens_details", out var details)
                        && details.ValueKind == JsonValueKind.Object
                        && details.TryGetProperty("reasoning_tokens", out var rt))
                        reasonTok = rt.GetInt64();
                }

                Interlocked.Add(ref _promptTokens, inTok);
                Interlocked.Add(ref _completionTokens, outTok);

                // 每张发票一行：想知道钱花在哪，看这行就够了。纯本地日志，不产生任何 API 费用。
                string reasonPart = reasonTok > 0 ? $" / 思考 {reasonTok}" : "";
                string attemptPart = attempt > 1 ? $"（第 {attempt} 次才成功）" : "";
                _log.Info($"      [AI] {ProviderName}/{_model} 输入 {inTok} / 输出 {outTok}{reasonPart}"
                        + $" / 耗时 {sw.Elapsed.TotalSeconds:0.0}s{attemptPart}");

                return ExtractContent(content);
            }
            catch (Exception ex) when (ex is TaskCanceledException || ex is OperationCanceledException
                                       || ex is HttpRequestException || ex is IOException)
            {
                sw.Stop();
                // .NET 8 里 HttpClient 超时抛 TaskCanceledException，内层是 TimeoutException
                bool isTimeout = (ex is TaskCanceledException || ex is OperationCanceledException)
                                 && ex.InnerException is TimeoutException;
                _log.Warn($"      [AI] 请求失败（{ProviderName}/{_model}，{sw.Elapsed.TotalSeconds:0.0}s，第 {attempt} 次）："
                        + ex.GetBaseException().Message);

                if (attempt == MaxAttempts) return null;

                if (isTimeout)
                {
                    // 明确告知成本：重试有重复计费的可能，换来的是这张票仍然由 AI 识别。
                    _log.Warn($"      [AI] 第 {attempt} 次等待 {RequestTimeout.TotalSeconds:0} 秒超时："
                            + "服务端可能已处理并计费，重试可能重复扣一次 token；"
                            + "仍优先保证识别成功率。");
                }

                var softWait = attempt == 1 ? RetryDelaySoftFail1 : RetryDelaySoftFail2;
                _log.Info($"      [AI] {softWait.TotalSeconds:0} 秒后重试…");
                Thread.Sleep(softWait);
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
                    var tm = Rx.First(raw, @"小\s*写[^\d]{0,40}?[¥￥]?\s*(\d[\d,]*(?:\.\d{1,2})?)");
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
