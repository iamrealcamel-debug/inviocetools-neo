// Core/ILogSink.cs —— 按功能从合并文件 Core.cs 拆分而来。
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

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace InvoiceTool.Core;

// ==================== ILogSink.cs ====================

/// <summary>日志级别：界面据此决定用哪种颜色显示。</summary>
public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// Core 不关心日志往哪里去：控制台、文件、WPF 的列表框都只是实现这个接口。
/// 实现方必须自己保证线程安全——批量解析是并发执行的。
/// </summary>
public interface ILogSink
{
    void Write(LogLevel level, string message);
}

/// <summary>什么都不做的日志（单元测试、静默模式用）。</summary>
public sealed class NullLogSink : ILogSink
{
    public static readonly NullLogSink Instance = new();

    private NullLogSink() { }

    public void Write(LogLevel level, string message) { }
}

public static class LogSinkExtensions
{
    public static void Info(this ILogSink? sink, string message) => sink?.Write(LogLevel.Info, message);

    public static void Success(this ILogSink? sink, string message) => sink?.Write(LogLevel.Success, message);

    public static void Warn(this ILogSink? sink, string message) => sink?.Write(LogLevel.Warning, message);

    public static void Error(this ILogSink? sink, string message) => sink?.Write(LogLevel.Error, message);
}
