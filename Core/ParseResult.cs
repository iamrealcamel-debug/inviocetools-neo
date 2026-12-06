// Core/ParseResult.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== ParseResult.cs ====================

/// <summary>单个 PDF 的解析结论。</summary>
public enum ParseStatus
{
    /// <summary>识别出一张有效发票。</summary>
    Ok,

    /// <summary>没有文字层，疑似扫描件 / 图片 PDF。</summary>
    Scanned,

    /// <summary>多页或多张发票号码，疑似汇总表。</summary>
    MultiNumber,

    /// <summary>发票特征不足，宁缺毋滥。</summary>
    LowScore,

    /// <summary>能读出文字，但不像发票。</summary>
    NotInvoice,

    /// <summary>读取或调用失败。</summary>
    Error,
}

public sealed class ParseResult
{
    public Invoice? Invoice { get; set; }

    public ParseStatus Status { get; set; } = ParseStatus.Ok;

    public string Message { get; set; } = "";

    public bool IsSuccess => Invoice != null && Status == ParseStatus.Ok;

    public static ParseResult Success(Invoice invoice) => new() { Invoice = invoice, Status = ParseStatus.Ok };

    public static ParseResult Fail(ParseStatus status, string message) => new() { Status = status, Message = message };
}
