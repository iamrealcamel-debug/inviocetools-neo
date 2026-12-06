// Core/FontManager.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== FontManager.cs ====================


/// <summary>
/// PDFsharp 需要一个字体解析器才能画中文。这里挑一个系统自带的中文字体，
/// 注册成单一字体族 <see cref="Family"/>，正文各字号都基于它派生。
/// </summary>
public static class FontManager
{
    public const string Family = "InvFont";

    private static readonly object Gate = new();
    private static bool _inited;

    public static bool IsInitialized => _inited;

    /// <summary>
    /// 注册系统中文字体；找不到可用字体时抛出异常（调用方负责提示客户）。
    /// 重复调用只会真正执行一次。
    /// </summary>
    public static bool Init()
    {
        if (_inited) return true;

        lock (Gate)
        {
            if (_inited) return true;

            var fontDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            var candidates = new[]
            {
                Path.Combine(fontDir, "msyh.ttf"),
                Path.Combine(fontDir, "msyhbd.ttf"),
                Path.Combine(fontDir, "Deng.ttf"),
                Path.Combine(fontDir, "simhei.ttf"),
                Path.Combine(fontDir, "simfang.ttf"),
            };

            var found = candidates.FirstOrDefault(File.Exists)
                        ?? throw new InvalidOperationException("系统缺少中文字体，无法生成 PDF。");

            try { GlobalFontSettings.FontResolver = new SingleFontResolver(found); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* 已注册过就沿用旧的 */ }

            _inited = true;
            return true;
        }
    }

    /// <summary>整个 PDF 只用一个字体文件，够用且省事。</summary>
    private sealed class SingleFontResolver(string path) : IFontResolver
    {
        public byte[]? GetFont(string faceName) => File.ReadAllBytes(path);

        // 只有一个字体文件：粗体 / 斜体交给 PDFsharp 做模拟
        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
            => new(Family, isBold, isItalic);
    }
}
