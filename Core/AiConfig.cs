// Core/AiConfig.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== AiConfig.cs ====================

/// <summary>一份解析后的 AI 配置（注册表与 config.txt 合并的结果）。</summary>
public sealed class AiConfig
{
    public string Provider { get; set; } = "deepseek";

    public string ApiBase { get; set; } = "https://api.deepseek.com/v1";

    public string Model { get; set; } = "deepseek-chat";

    public string ApiKey { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>密钥的来源：注册表 / config.txt / 内置，仅用于界面提示。</summary>
    public string Source { get; set; } = "";

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public AiProviderInfo ProviderInfo => AiProviders.Find(Provider);

    public AiConfig Clone() => new()
    {
        Provider = Provider,
        ApiBase = ApiBase,
        Model = Model,
        ApiKey = ApiKey,
        Enabled = Enabled,
        Source = Source,
    };
}
