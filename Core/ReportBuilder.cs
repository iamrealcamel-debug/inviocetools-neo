// Core/ReportBuilder.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

// ==================== ReportBuilder.cs ====================


/// <summary>
/// 汇总 PDF 排版：封面摘要 → 发票明细表 → 每张发票的影像附页。
/// 全部尺寸都用 point，A4 纵向。
/// </summary>
public sealed class ReportBuilder : IDisposable
{
    // 这行必须排在其他静态字段之前：它先把中文字体注册好，
    // 后面的 XFont 才能按 "InvFont" 创建出来。
    internal static readonly bool FontsReady = FontManager.Init();

    private readonly PdfDocument _doc = new();
    private XGraphics? _gfx;
    private double _y;

    private readonly double _pw = XUnit.FromMillimeter(210).Point;
    private readonly double _ph = XUnit.FromMillimeter(297).Point;

    private const double MX = 30;   // 左边距
    private const double MT = 60;   // 上边距
    private const double MB = 80;   // 下边距（留出页脚）
    private const double RowH = 24; // 表格行高

    private double ContentW => _pw - 2 * MX;

    private static readonly XColor ColorPrimary = XColor.FromArgb(0x1B, 0x3A, 0x57);
    private static readonly XColor ColorText = XColor.FromArgb(0x1D, 0x1D, 0x1F);
    private static readonly XColor ColorMuted = XColor.FromArgb(0x6E, 0x76, 0x81);
    private static readonly XColor ColorLine = XColor.FromArgb(0xD9, 0xDE, 0xE4);
    private static readonly XColor ColorZebra = XColor.FromArgb(0xF7, 0xF9, 0xFB);
    private static readonly XColor ColorTotalBg = XColor.FromArgb(0xED, 0xF1, 0xF5);

    private static readonly XBrush BrushPrimary = new XSolidBrush(ColorPrimary);
    private static readonly XBrush BrushText = new XSolidBrush(ColorText);
    private static readonly XBrush BrushMuted = new XSolidBrush(ColorMuted);
    private static readonly XBrush BrushZebra = new XSolidBrush(ColorZebra);
    private static readonly XBrush BrushTotalBg = new XSolidBrush(ColorTotalBg);
    private static readonly XPen PenLine = new(ColorLine, 0.5);
    private static readonly XPen PenPrimary = new(ColorPrimary, 1.2);
    private static readonly XPen PenPrimaryThin = new(ColorPrimary, 0.6);

    private static readonly XFont FEnTag = new(FontManager.Family, 7.5, XFontStyleEx.Bold);
    private static readonly XFont FTitle = new(FontManager.Family, 20, XFontStyleEx.Bold);
    private static readonly XFont FSub = new(FontManager.Family, 9, XFontStyleEx.Regular);
    private static readonly XFont FLabel = new(FontManager.Family, 7.5, XFontStyleEx.Regular);
    private static readonly XFont FValue = new(FontManager.Family, 9.5, XFontStyleEx.Regular);
    private static readonly XFont FSection = new(FontManager.Family, 12, XFontStyleEx.Bold);
    private static readonly XFont FHead = new(FontManager.Family, 7.5, XFontStyleEx.Bold);
    private static readonly XFont FCell = new(FontManager.Family, 7.5, XFontStyleEx.Regular);
    private static readonly XFont FTotal = new(FontManager.Family, 8.5, XFontStyleEx.Bold);
    private static readonly XFont FBadge = new(FontManager.Family, 10, XFontStyleEx.Bold);
    private static readonly XFont FFooter = new(FontManager.Family, 7.5, XFontStyleEx.Regular);

    private static readonly XStringFormat FmtNearCenter = new() { Alignment = XStringAlignment.Near, LineAlignment = XLineAlignment.Center };
    private static readonly XStringFormat FmtCenterCenter = new() { Alignment = XStringAlignment.Center, LineAlignment = XLineAlignment.Center };
    private static readonly XStringFormat FmtFarCenter = new() { Alignment = XStringAlignment.Far, LineAlignment = XLineAlignment.Center };

    public ReportBuilder()
    {
        NewPage();
        _y = MT;
    }

    private XGraphics G => _gfx!;

    public void Dispose()
    {
        _gfx?.Dispose();
        _gfx = null;
    }

    /// <summary>默认输出文件名：发票汇总_HHmmss.pdf（和源发票放在同一个文件夹）。</summary>
    public static string CreateDefaultOutputPath(string folder)
        => Path.Combine(folder, $"发票汇总_{DateTime.Now:HHmmss}.pdf");

    /// <summary>生成汇总 PDF。<paramref name="reportTitle"/> 不为空时覆盖默认标题。</summary>
    /// <param name="complianceEnabled">本次是否启用了费用合规检查；只有启用且确有核减时，才在表尾输出合规结论行。</param>
    public static void Build(string outPath, IReadOnlyList<Invoice> all,
                             string? reimburser = null, string? reportTitle = null,
                             bool complianceEnabled = false)   // ★ 新增 reportTitle
    {
        ArgumentException.ThrowIfNullOrEmpty(outPath);
        if (all == null || all.Count == 0)
            throw new ArgumentException("没有可汇总的发票。", nameof(all));

        using var rb = new ReportBuilder();
        rb.Render(outPath, all, reimburser, reportTitle, complianceEnabled);
    }

    // ★ 新增 reportTitle 参数
    private void Render(string outPath, IReadOnlyList<Invoice> all,
                        string? reimburser, string? reportTitle, bool complianceEnabled)
    {
        var ordered = all.OrderBy(i => i.Category)
                         .ThenBy(i => i.Date)
                         .ThenBy(i => i.Number)
                         .ToList();

        string buyer = all.GroupBy(i => i.BuyerName).OrderByDescending(g => g.Count()).First().Key;
        string buyerTax = all.GroupBy(i => i.BuyerTaxId).OrderByDescending(g => g.Count()).First().Key;
        var minD = all.Min(i => i.Date);
        var maxD = all.Max(i => i.Date);
        decimal tAmt = ordered.Sum(x => x.Amount);
        decimal tTax = ordered.Sum(x => x.Tax);
        decimal tTot = ordered.Sum(x => x.Total);
        // 费用合规：住宿行已按标准截取，tTot 本身就是截取后的合计；
        // tDeduct 只用于表尾「共核减 ¥X」的说明。
        decimal tDeduct = ordered.Sum(x => x.Deducted);

        // ★ 传入 reportTitle
        DrawCoverHeader(buyer, buyerTax, minD, maxD, ordered.Count, tTot, reimburser, reportTitle);
        DrawInvoiceTable(ordered, tAmt, tTax, tTot, tDeduct, complianceEnabled);
        DrawThumbnails(ordered);

        _gfx?.Dispose();
        _gfx = null;
        DrawFooters();
        _doc.Save(outPath);
        _doc.Dispose();
    }

    private void NewPage()
    {
        _gfx?.Dispose();
        var page = _doc.AddPage();
        page.Width = XUnit.FromMillimeter(210);
        page.Height = XUnit.FromMillimeter(297);
        _gfx = XGraphics.FromPdfPage(page);
        _y = MT;
    }

    private void Need(double h)
    {
        if (_y + h > _ph - MB) NewPage();
    }

    private string FitText(string s, XFont font, double maxW)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (G.MeasureString(s, font).Width <= maxW) return s;

        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            var t = s[..mid] + "…";
            if (G.MeasureString(t, font).Width <= maxW) lo = mid; else hi = mid - 1;
        }
        return lo > 0 ? s[..lo] + "…" : "";
    }

    // ==================== 封面 ====================
    // ★ 新增 reportTitle 参数，标题可自定义
    private void DrawCoverHeader(string buyer, string buyerTax, DateTime minD, DateTime maxD,
                                 int count, decimal total, string? reimburser, string? reportTitle = null)
    {
        _y = MT;
        G.DrawString("EXPENSE SUMMARY  ·  TRAVEL & ENTERTAINMENT", FEnTag, BrushPrimary, new XRect(MX, _y, ContentW, FEnTag.Height), FmtNearCenter);
        _y += FEnTag.Height + 8;

        // ★ 标题：填写了就覆盖默认的「差旅费发票汇总表」
        string title = string.IsNullOrWhiteSpace(reportTitle) ? "差旅费发票汇总表" : reportTitle.Trim();
        G.DrawString(title, FTitle, BrushText, new XRect(MX, _y, ContentW, FTitle.Height), FmtNearCenter);

        _y += FTitle.Height + 4;
        G.DrawString("Travel & Expense Invoice Summary", FSub, BrushMuted, new XRect(MX, _y, ContentW, FSub.Height), FmtNearCenter);
        _y += FSub.Height + 10;
        G.DrawLine(PenPrimary, MX, _y, MX + ContentW, _y);
        _y += 18;

        var colW = ContentW / 2;
        var who = string.IsNullOrWhiteSpace(reimburser) ? "—" : reimburser.Trim();

        // 左列：报销主体（购买方 / 税号 / 期间）
        // 右列：报销人 + 金额与张数
        DrawMeta(MX, colW, "购买方 / BUYER", buyer);
        DrawMeta(MX + colW, colW, "报销人 / REIMBURSER", who);
        _y += 40;
        DrawMeta(MX, colW, "纳税人识别号 / TAX ID", string.IsNullOrEmpty(buyerTax) ? "-" : buyerTax);
        DrawMeta(MX + colW, colW, "价税合计 / TOTAL", $"¥ {total:#,##0.00}");
        _y += 40;
        DrawMeta(MX, colW, "开票日期 / PERIOD", $"{minD:yyyy-MM-dd}  至  {maxD:yyyy-MM-dd}");
        DrawMeta(MX + colW, colW, "票据张数 / COUNT", $"{count} 张");
        _y += 50;
    }

    private void DrawMeta(double x, double w, string label, string value)
    {
        G.DrawString(label, FLabel, BrushMuted, new XRect(x, _y, w, FLabel.Height), FmtNearCenter);
        // 值太长时截断加省略号，避免压到右列
        var text = FitText(value, FValue, w - 6);
        G.DrawString(text, FValue, BrushText, new XRect(x, _y + FLabel.Height + 4, w, FValue.Height), FmtNearCenter);
    }

    // ==================== 明细表 ====================
    private void DrawInvoiceTable(List<Invoice> ordered, decimal tAmt, decimal tTax, decimal tTot,
                                  decimal tDeduct, bool complianceEnabled)
    {
        Need(60);
        G.DrawString("Invoice Detail  /  发票明细", FSection, BrushPrimary, new XRect(MX, _y, ContentW, FSection.Height), FmtNearCenter);
        _y += FSection.Height + 6;
        G.DrawLine(PenPrimaryThin, MX, _y, MX + ContentW, _y);
        _y += 12;

        // 明细表仍是 7 列；启用合规检查时，住宿那一行的金额/价税合计已按
        // 「标准 × 晚数」截取，合计随行值走，表外只补一行核减说明。
        var widths = new double[] { 24, 160, 110, 55, 60, 55, ContentW - 464 };
        var headers = new[] { "No.", "开票单位（销售方）", "发票号码", "类别", "金额", "税额", "价税合计" };
        var aligns = new[]
        {
            XStringAlignment.Center, XStringAlignment.Near, XStringAlignment.Near,
            XStringAlignment.Near, XStringAlignment.Far, XStringAlignment.Far, XStringAlignment.Far
        };

        DrawTableHeader(headers, widths, aligns);
        for (int i = 0; i < ordered.Count; i++)
        {
            var inv = ordered[i];
            var cells = new[]
            {
                (i + 1).ToString("00"), SellerDisplay(inv), inv.Number, inv.Category,
                inv.Amount.ToString("#,##0.00"), inv.Tax.ToString("#,##0.00"), inv.Total.ToString("#,##0.00")
            };
            if (_y + RowH > _ph - MB) { NewPage(); DrawTableHeader(headers, widths, aligns); }
            DrawTableRow(cells, widths, aligns, i % 2 == 1);
        }

        // 分类小计（票面口径）
        var groups = ordered.GroupBy(i => i.Category)
                            .Select(g => new { Category = g.Key, Total = g.Sum(x => x.Total) })
                            .OrderByDescending(g => g.Total)
                            .ToList();

        // 只有「勾选了合规检查」并且「确实有超标核减」时才输出这一行；
        // 未启用合规、或全部未超标，PDF 与旧版完全一致。
        bool showCompliance = complianceEnabled && tDeduct > 0;

        // 表格尾部（分类小计 / 合规结论 / 合计）当作一个整体预留空间：
        // 要么全部留在当前页，要么整体翻到下一页，不会出现合计被单独挤走、
        // 中间留下一大块空白的情况。
        int tailRows = showCompliance ? 3 : 2;
        Need(RowH * tailRows);

        if (groups.Count > 0)
        {
            G.DrawRectangle(new XSolidBrush(XColor.FromArgb(248, 249, 250)), MX, _y, ContentW, RowH);
            G.DrawLine(PenLine, MX, _y + RowH, MX + ContentW, _y + RowH);

            var summaryText = "  分类小计：" + string.Join("   ·   ", groups.Select(g => $"{g.Category} ¥{g.Total:#,##0.00}"));
            var fmt = new XStringFormat { Alignment = XStringAlignment.Near, LineAlignment = XLineAlignment.Center };
            G.DrawString(summaryText, FCell, BrushText, new XRect(MX + 4, _y, ContentW - 8, RowH), fmt);
            _y += RowH;
        }

        // 费用合规自成一行：白底 + 上下分隔线，靠灰字和分类小计区分开
        // （两块灰底直接相邻会糊成一大块，看不出是两行）。
        if (showCompliance)
        {
            G.DrawLine(PenLine, MX, _y, MX + ContentW, _y);
            G.DrawLine(PenLine, MX, _y + RowH, MX + ContentW, _y + RowH);

            int overCount = ordered.Count(x => x.Deducted > 0);
            string complianceText = $"  费用合规核减：超标 {overCount} 张，共核减 ¥{tDeduct:#,##0.00}（已按标准截取，未计入合计）";
            var fmtCompliance = new XStringFormat { Alignment = XStringAlignment.Near, LineAlignment = XLineAlignment.Center };
            G.DrawString(FitText(complianceText, FCell, ContentW - 8), FCell, BrushMuted,
                         new XRect(MX + 4, _y, ContentW - 8, RowH), fmtCompliance);
            _y += RowH;
        }

        if (_y + RowH > _ph - MB) { NewPage(); DrawTableHeader(headers, widths, aligns); }

        DrawTotalRow(
            ["", "合计  /  TOTAL", $"{ordered.Count} 张", "",
             tAmt.ToString("#,##0.00"), tTax.ToString("#,##0.00"), tTot.ToString("#,##0.00")],
            widths, aligns);
    }

    private void DrawTableHeader(string[] headers, double[] widths, XStringAlignment[] aligns)
    {
        const double h = 22;
        G.DrawRectangle(BrushPrimary, MX, _y, ContentW, h);
        double x = MX;
        for (int i = 0; i < headers.Length; i++)
        {
            var fmt = new XStringFormat { Alignment = aligns[i], LineAlignment = XLineAlignment.Center };
            G.DrawString(headers[i], FHead, XBrushes.White, new XRect(x + 4, _y, widths[i] - 8, h), fmt);
            x += widths[i];
        }
        _y += h;
    }

    private void DrawTableRow(string[] cells, double[] widths, XStringAlignment[] aligns, bool zebra)
    {
        if (zebra) G.DrawRectangle(BrushZebra, MX, _y, ContentW, RowH);
        double x = MX;
        for (int i = 0; i < widths.Length; i++)
        {
            var fmt = new XStringFormat { Alignment = aligns[i], LineAlignment = XLineAlignment.Center };
            var t = FitText(cells[i] ?? "", FCell, widths[i] - 8);
            G.DrawString(t, FCell, BrushText, new XRect(x + 4, _y, widths[i] - 8, RowH), fmt);
            x += widths[i];
        }
        _y += RowH;
    }

    private void DrawTotalRow(string[] cells, double[] widths, XStringAlignment[] aligns)
    {
        G.DrawRectangle(BrushTotalBg, MX, _y, ContentW, RowH);
        G.DrawLine(PenPrimary, MX, _y, MX + ContentW, _y);
        G.DrawLine(PenPrimary, MX, _y + RowH, MX + ContentW, _y + RowH);
        double x = MX;
        for (int i = 0; i < widths.Length; i++)
        {
            var fmt = new XStringFormat { Alignment = aligns[i], LineAlignment = XLineAlignment.Center };
            G.DrawString(cells[i] ?? "", FTotal, BrushText, new XRect(x + 4, _y, widths[i] - 8, RowH), fmt);
            x += widths[i];
        }
        _y += RowH;
    }

    // ==================== 影像附页 ====================
    private void DrawThumbnails(List<Invoice> ordered)
    {
        // 逐张渲染、画完立刻 Dispose。以前是先把每张发票的首页位图全部收进 List，
        // 最后统一画——一张 A4 页 300dpi 的位图约 35MB，50 张就是 GB 级，机器差一点直接 OOM。
        // 现在同一时刻内存里最多只有 1 张图（渲染 → 画 → 释放），内存占用与发票数量无关。
        int rendered = 0;

        for (int idx = 0; idx < ordered.Count; idx++)
        {
            SKBitmap? img = null;
            try
            {
                using var fs = File.OpenRead(ordered[idx].FilePath);
                var images = PDFtoImage.Conversion.ToImages(fs).ToList();

                if (images.Count > 0) img = images[0];          // 只保留首页
                for (int i = 1; i < images.Count; i++) images[i].Dispose();
            }
            catch
            {
                // 单张影像失败不影响整体汇总
                continue;
            }

            if (img == null) continue;

            try
            {
                if (rendered % 2 == 0)                          // 一页两张卡片
                {
                    NewPage();
                    DrawThumbnailPageHeader();
                }

                DrawSingleCard(idx + 1, ordered[idx], img);
                rendered++;
            }
            finally
            {
                img.Dispose();                                  // 画完立刻释放
            }
        }
    }

    private void DrawThumbnailPageHeader()
    {
        _y = MT;
        G.DrawString("APPENDIX  ·  INVOICE IMAGES", FEnTag, BrushPrimary, new XRect(MX, _y, ContentW, FEnTag.Height), FmtNearCenter);
        _y += FEnTag.Height + 8;
        G.DrawString("发票影像", FTitle, BrushText, new XRect(MX, _y, ContentW, FTitle.Height), FmtNearCenter);
        _y += FTitle.Height + 6;
        G.DrawLine(PenPrimary, MX, _y, MX + ContentW, _y);
        _y += 16;
    }

    private void DrawSingleCard(int displayIndex, Invoice inv, SKBitmap img)
    {
        const double headerH = 46;
        const double maxImgH = 250;
        const double bottomMargin = 24;

        DrawCardHeader(displayIndex, inv);
        _y += headerH;

        if (img is { Width: > 0, Height: > 0 })
        {
            double ratio = (double)img.Width / img.Height;
            double imgW = ContentW - 40;
            double imgH = imgW / ratio;
            if (imgH > maxImgH) { imgH = maxImgH; imgW = imgH * ratio; }
            double imgX = MX + (ContentW - imgW) / 2;

            // 影像页用 JPEG：同一张发票 PNG 转 JPEG 体积通常能小一个数量级，
            // 扫描件/电子发票的清晰度在 82 质量下肉眼无差。
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 82);
            using var ms = new MemoryStream(data.ToArray());
            using var xImg = XImage.FromStream(ms);

            G.DrawRectangle(XBrushes.White, imgX, _y, imgW, imgH);
            G.DrawRectangle(PenLine, imgX - 0.5, _y - 0.5, imgW + 1, imgH + 1);
            G.DrawImage(xImg, imgX, _y, imgW, imgH);
            _y += imgH + bottomMargin;
        }
    }

    private void DrawCardHeader(int idx, Invoice inv)
    {
        const double badgeW = 36;
        const double badgeH = 22;

        G.DrawRectangle(BrushPrimary, MX, _y, badgeW, badgeH);
        G.DrawString(idx.ToString("00"), FBadge, XBrushes.White, new XRect(MX, _y, badgeW, badgeH), FmtCenterCenter);
        G.DrawString($"¥ {inv.Total:#,##0.00}", FTotal, BrushPrimary, new XRect(MX + ContentW - 120, _y, 120, badgeH), FmtFarCenter);

        string mid = $"发票号 {inv.Number}  ·  {inv.Category}";
        G.DrawString(mid, FHead, BrushPrimary, new XRect(MX + badgeW + 12, _y, ContentW - badgeW - 12 - 130, badgeH), FmtNearCenter);
        G.DrawString(SellerDisplay(inv), FCell, BrushMuted, new XRect(MX, _y + 24, ContentW, 16), FmtNearCenter);
    }

    /// <summary>汇总表单位列展示名：名称不可靠时标注"待核"，指向本页发票影像，不输出脏文本。</summary>
    private static string SellerDisplay(Invoice inv)
        => inv.NameUnreliable ? "（单位待核 · 见本页发票影像）" : inv.SellerName;

    // ==================== 页脚 ====================
    private void DrawFooters()
    {
        int total = _doc.PageCount;
        for (int i = 0; i < total; i++)
        {
            var page = _doc.Pages[i];
            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            double y = _ph - 42;
            gfx.DrawLine(PenLine, MX, y, _pw - MX, y);
            gfx.DrawString("差旅费发票汇总  ·  Confidential  ·  内部资料", FFooter, BrushMuted, new XRect(MX, y + 8, ContentW / 2, 12), FmtNearCenter);
            gfx.DrawString($"Page {i + 1} of {total}", FFooter, BrushMuted, new XRect(MX, y + 8, ContentW, 12), FmtFarCenter);
        }
    }
}
