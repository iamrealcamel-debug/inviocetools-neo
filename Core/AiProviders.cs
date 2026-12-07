// Core/AiProviders.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== AiProviders.cs ====================

/// <summary>一个可用的大模型服务商（都是 OpenAI 兼容的 /chat/completions 接口）。</summary>
public sealed class AiProviderInfo
{
    public AiProviderInfo(
        string id,
        string display,
        string apiBase,
        string model,
        string keyUrl,
        string hint,
        bool keyOptional = false,
        decimal inputCostPerM = 0,
        decimal outputCostPerM = 0)
    {
        Id = id;
        Display = display;
        ApiBase = apiBase;
        Model = model;
        KeyUrl = keyUrl;
        Hint = hint;
        KeyOptional = keyOptional;
        InputCostPerM = inputCostPerM;
        OutputCostPerM = outputCostPerM;
    }

    public string Id { get; }

    public string Display { get; }

    public string ApiBase { get; }

    public string Model { get; }

    /// <summary>去申请密钥的页面，空表示没有（自定义 / 本地模型）。</summary>
    public string KeyUrl { get; }

    public string Hint { get; }

    /// <summary>本地模型可以不带密钥。</summary>
    public bool KeyOptional { get; }

    /// <summary>估算指导价（元 / 每百万 token），仅用于费用预估，请以服务商官方计费为准。</summary>
    public decimal InputCostPerM { get; }

    public decimal OutputCostPerM { get; }

    /// <summary>去掉括号 / 后缀说明的短名字，用于状态栏。</summary>
    public string ShortName
    {
        get
        {
            var s = Display;
            int i = s.IndexOf('（');
            if (i > 0) s = s[..i];
            i = s.IndexOf('·');
            if (i > 0) s = s[..i];
            return s.Trim();
        }
    }

    public override string ToString() => Display;
}

/// <summary>内置的服务商目录。</summary>
public static class AiProviders
{
    public static readonly AiProviderInfo[] All =
    [
        new("deepseek", "DeepSeek 深度求索（推荐）", "https://api.deepseek.com/v1", "deepseek-chat",
            "https://platform.deepseek.com/api_keys",
            "deepseek-chat 便宜、中文强，识别发票完全够用；充值后按量计费。",
            inputCostPerM: 1.0m, outputCostPerM: 2.0m),

        new("xiaomi", "小米 MiMo", "https://api.xiaomimimo.com/v1", "mimo-v2.6-flash",
            "https://platform.xiaomimimo.com/",
            "小米账号登录 platform.xiaomimimo.com，控制台建 API Key（sk- 开头）；flash ¥1/¥2 每百万 token，"
          + "识别发票够用；要更强可把模型改成 mimo-v2.6-pro（¥3/¥6）。",
            inputCostPerM: 1.0m, outputCostPerM: 2.0m),

        new("qwen", "通义千问 · 阿里云百炼", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus",
            "https://bailian.console.aliyun.com/",
            "百炼控制台 → API-KEY 管理里创建；新用户有免费额度。",
            inputCostPerM: 0.8m, outputCostPerM: 2.0m),

        new("kimi", "Kimi · 月之暗面", "https://api.moonshot.cn/v1", "moonshot-v1-8k",
            "https://platform.moonshot.cn/console/api-keys",
            "moonshot-v1-8k 单价低、长文本友好，适合一页发票。",
            inputCostPerM: 12.0m, outputCostPerM: 12.0m),

        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash",
            "https://bigmodel.cn/usercenter/apikeys",
            "glm-4-flash 有免费额度，速度较快。",
            inputCostPerM: 0.1m, outputCostPerM: 0.1m),

        new("siliconflow", "硅基流动 SiliconFlow", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-14B-Instruct",
            "https://cloud.siliconflow.cn/account/ak",
            "聚合平台，模型名可换成任意 OpenAI 兼容模型（如 Qwen/Qwen2.5-7B-Instruct）。",
            inputCostPerM: 0.6m, outputCostPerM: 0.6m),

        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4o-mini",
            "https://platform.openai.com/api-keys",
            "国内直连不通，需要自备代理，把上面的接口地址改成中转地址。",
            inputCostPerM: 1.1m, outputCostPerM: 4.3m),

        new("custom", "自定义 / 本地模型（OpenAI 兼容）", "http://127.0.0.1:11434/v1", "qwen2.5:7b",
            "",
            "可填 vLLM、Ollama、One-API 等地址；本地模型不填密钥也能用（接口地址 + /chat/completions）。",
            keyOptional: true, inputCostPerM: 0m, outputCostPerM: 0m),
    ];

    public static AiProviderInfo Find(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var hit = All.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return All[0];
    }

    /// <summary>根据 api_base 反推服务商，用于识别手写的 config.txt / 老版本配置。</summary>
    public static string GuessId(string? apiBase)
    {
        if (string.IsNullOrWhiteSpace(apiBase)) return All[0].Id;
        var b = apiBase.TrimEnd('/').ToLowerInvariant();
        foreach (var p in All)
        {
            if (p.Id == "custom") continue;
            if (b == p.ApiBase.TrimEnd('/').ToLowerInvariant()) return p.Id;
        }
        if (b.Contains("deepseek")) return "deepseek";
        if (b.Contains("dashscope") || b.Contains("aliyun")) return "qwen";
        if (b.Contains("moonshot")) return "kimi";
        if (b.Contains("bigmodel") || b.Contains("zhipu")) return "zhipu";
        if (b.Contains("siliconflow")) return "siliconflow";
        if (b.Contains("openai.com")) return "openai";
        return "custom";
    }
}
//（注：内容由AI生成）
