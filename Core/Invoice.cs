// Core/Invoice.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== Invoice.cs ====================

/// <summary>一张发票的结构化信息。</summary>
public sealed class Invoice
{
    /// <summary>来源 PDF 的完整路径，生成影像附页时要用。</summary>
    public string FilePath { get; set; } = "";

    public string Number { get; set; } = "";

    public DateTime Date { get; set; }

    public string BuyerName { get; set; } = "";

    public string BuyerTaxId { get; set; } = "";

    public string SellerName { get; set; } = "";

    public string SellerTaxId { get; set; } = "";

    /// <summary>票面项目名称，多级用 * 连接。</summary>
    public string ItemName { get; set; } = "";

    /// <summary>行程 / 入住 / 保单等备注。</summary>
    public string Description { get; set; } = "";

    public string Category { get; set; } = "其他";

    /// <summary>税率，例如 0.06。</summary>
    public decimal Rate { get; set; }

    /// <summary>不含税金额。</summary>
    public decimal Amount { get; set; }

    /// <summary>税额。</summary>
    public decimal Tax { get; set; }

    /// <summary>价税合计。</summary>
    public decimal Total { get; set; }

    /// <summary>解析时读到的 PDF 原文，费用合规检查（住宿晚数）时要用。</summary>
    public string RawText { get; set; } = "";

    /// <summary>费用合规：识别出的住宿晚数（仅住宿费有意义，0 = 未做检查）。</summary>
    public int StayNights { get; set; }

    /// <summary>费用合规：该发票适用的每晚住宿标准（0 = 未做检查）。</summary>
    public decimal NightlyStandard { get; set; }

    /// <summary>
    /// 费用合规：被核减掉的金额（未启用合规检查或未超标时恒为 0）。
    /// 启用合规时，住宿行的 Amount / Total 已经按「标准 × 晚数」截取过，
    /// 这个字段只记录「票面 − 截取后」的差值，用来在表尾说明共核减了多少。
    /// </summary>
    public decimal Deducted { get; set; }

    /// <summary>购销方名称不可靠（抽到表头串/碎片）时置 true，汇总表单位列标注"待核"。</summary>
    public bool NameUnreliable { get; set; }
}
