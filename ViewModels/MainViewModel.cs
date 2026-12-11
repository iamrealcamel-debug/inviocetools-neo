// ViewModels/MainViewModel.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== MainViewModel.cs ====================
namespace InvoiceTool.ViewModels
{
    using System.Collections.ObjectModel;
    using System.IO;
    using System.Windows;
    using System.Windows.Threading;
    using InvoiceTool.Core;
    using InvoiceTool.Infrastructure;
    using InvoiceTool.Services;
    using InvoiceTool.Views;

/// <summary>一行日志：文本 + 级别（级别只影响颜色）。</summary>
public sealed class LogEntry(string text, LogLevel level)
{
    public string Text { get; } = text;

    public LogLevel Level { get; } = level;
}

/// <summary>强制所有修改都发生在 UI 线程的集合，根治「ItemsControl 与项源不一致」。</summary>
public class UiObservableCollection<T> : System.Collections.ObjectModel.ObservableCollection<T>
{
    private static void Run(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.Invoke(action);
    }

    protected override void InsertItem(int index, T item) => Run(() => base.InsertItem(index, item));
    protected override void RemoveItem(int index) => Run(() => base.RemoveItem(index));
    protected override void ClearItems() => Run(() => base.ClearItems());
    protected override void SetItem(int index, T item) => Run(() => base.SetItem(index, item));
    protected override void MoveItem(int o, int n) => Run(() => base.MoveItem(o, n));
}
/// <summary>
/// 主窗口的 ViewModel：负责流程编排（选目录 → 解析 → 汇总 → 打开），
/// 具体的识别逻辑都在 InvoiceTool.Core 里。
/// </summary>
public sealed class MainViewModel : ObservableObject, ILogSink
{
    private const int MaxLogEntries = 5000;

    private readonly IDialogService _dialog;
    private readonly Dispatcher _dispatcher;
    private CancellationTokenSource? _cts;

    private string _folderPath = "";
    private bool _isBusy;
    private bool _showAiDetail;
    private bool _expenseCompliance;
    private bool _checkHistory = UiSettings.CheckHistory;
    private string _reimburser = UiSettings.Reimburser;
    private string _reportTitle = UiSettings.ReportTitle;   // ★ 新增：报销标题字段
    private string _aiStatusText = "AI：读取配置中…";
    private LogLevel _aiStatusLevel = LogLevel.Info;
    private double _progressValue;
    private double _progressMaximum = 1;
    private string _progressText = "";
    private bool _isProgressVisible;
    private bool _hasLogs;

    public MainViewModel(IDialogService dialog)
    {
        _dialog = dialog;
        _dispatcher = Dispatcher.CurrentDispatcher;

        BrowseCommand = new RelayCommand(Browse, () => !IsBusy);
        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsBusy);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        AiSettingsCommand = new RelayCommand(() => OpenAiSetup(firstRun: false), () => !IsBusy);
        ResetAiCommand = new RelayCommand(ResetAi, () => !IsBusy);
        CopyLogCommand = new RelayCommand(CopyLog, () => HasLogs);
        ClearLogCommand = new RelayCommand(ClearLog, () => HasLogs);
        RestartNormallyCommand = new RelayCommand(RestartNormally, () => IsRestricted);

        RefreshAiStatus();

        // ★ 新增：启动时提示网络状态
        if (!IsNetworkAvailable())
        {
            Write(LogLevel.Warning, "⚠ 当前未连接网络，AI 识别不可用（仅本地正则识别）。");
            Write(LogLevel.Warning, "  如需 AI 辅助识别，请连接网络后重启程序。");
            AiStatusText = "AI：未联网，无法识别（请连接网络）";
            AiStatusLevel = LogLevel.Warning;
        }

        IsRestricted = Diagnostics.IsRestricted;
                // ★ 新增：监听网络变化，联网/断网时自动刷新状态
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged +=
            (_, e) =>
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (e.IsAvailable)
                    {
                        Write(LogLevel.Success, "✓ 网络已恢复，AI 识别可用。");
                        RefreshAiStatus();
                    }
                    else
                    {
                        Write(LogLevel.Warning, "⚠ 网络已断开，AI 识别将不可用。");
                        AiStatusText = "AI：网络已断开（请连接网络）";
                        AiStatusLevel = LogLevel.Warning;
                    }
                }));
            };
    }

    // ==================== 数据 ====================
    public ObservableCollection<LogEntry> Logs { get; } = new UiObservableCollection<LogEntry>();

    public string WindowTitle => $"{AppInfo.ProductName} v{AppInfo.Version}  {AppInfo.BuildDate}发布";

    public string FolderPath
    {
        get => _folderPath;
        set
        {
            if (!SetProperty(ref _folderPath, value)) return;
            OnPropertyChanged(nameof(HasFolder));
        }
    }

    public bool HasFolder => !string.IsNullOrWhiteSpace(FolderPath);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            UpdateCommands();
        }
    }

    public bool IsIdle => !IsBusy;

    /// <summary>进程是否运行在低完整性（受限）环境：此时写任何正常目录都会失败。</summary>
    public bool IsRestricted { get; }

    /// <summary>受限时界面上显示的提示条文字；正常时为空。</summary>
    public string RestrictedWarning => IsRestricted
        ? "当前以「受限方式」运行（完整性级别 Low）：只能写程序目录，TEMP / 用户目录 / 发票目录都会被拒绝。"
          + " 请在文件资源管理器里直接双击 InvoiceTool.exe（或桌面快捷方式）重新打开，即可正常写回发票目录。"
        : "";

    /// <summary>报销人：会印在汇总 PDF 封面，并在下次打开时自动带出。</summary>
    public string Reimburser
    {
        get => _reimburser;
        set
        {
            if (!SetProperty(ref _reimburser, value)) return;
            UiSettings.Reimburser = value;
        }
    }

    /// <summary>★ 新增：报销标题，不填用默认「差旅费发票汇总表」，填写后覆盖 PDF 封面标题。</summary>
    public string ReportTitle
    {
        get => _reportTitle;
        set
        {
            if (!SetProperty(ref _reportTitle, value)) return;
            UiSettings.ReportTitle = value;
        }
    }

    /// <summary>「显示 AI 交互」：把发给模型的原文和模型回复打进日志。</summary>
    public bool ShowAiDetail
    {
        get => _showAiDetail;
        set => SetProperty(ref _showAiDetail, value);
    }

    /// <summary>
    /// 「费用合规」：住宿费发票按地区标准核减——北京/上海/广州/深圳/三亚 300 元/晚，
    /// 其他地区 200 元/晚，超出部分不计入汇总表。
    /// </summary>
    public bool ExpenseCompliance
    {
        get => _expenseCompliance;
        set => SetProperty(ref _expenseCompliance, value);
    }

    /// <summary>
    /// 「历史查重」：生成汇总前对照本机历史提交记录，把重复发票逐张写进日志——
    /// 只提示、不剔除（同一个文件夹会分批跑好几次补漏票，历史重复必须照常进汇总）。
    /// 历史记录本身每次成功生成后都会记，与本开关无关（开关只决定「提示」，不决定「记账」）。
    /// </summary>
    public bool CheckHistory
    {
        get => _checkHistory;
        set
        {
            if (!SetProperty(ref _checkHistory, value)) return;
            UiSettings.CheckHistory = value;
        }
    }

    public string AiStatusText
    {
        get => _aiStatusText;
        private set => SetProperty(ref _aiStatusText, value);
    }

    public LogLevel AiStatusLevel
    {
        get => _aiStatusLevel;
        private set => SetProperty(ref _aiStatusLevel, value);
    }

    public bool HasLogs
    {
        get => _hasLogs;
        private set
        {
            if (!SetProperty(ref _hasLogs, value)) return;
            UpdateCommands();
        }
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    public double ProgressMaximum
    {
        get => _progressMaximum;
        private set => SetProperty(ref _progressMaximum, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public bool IsProgressVisible
    {
        get => _isProgressVisible;
        private set => SetProperty(ref _isProgressVisible, value);
    }

    // ==================== 命令 ====================
    public RelayCommand BrowseCommand { get; }

    public AsyncRelayCommand StartCommand { get; }

    public RelayCommand CancelCommand { get; }

    public RelayCommand AiSettingsCommand { get; }

    public RelayCommand ResetAiCommand { get; }

    public RelayCommand CopyLogCommand { get; }

    public RelayCommand ClearLogCommand { get; }

    /// <summary>受限运行时，用资源管理器（explorer.exe）重新拉起自己，拿到正常权限。</summary>
    public RelayCommand RestartNormallyCommand { get; }

    // ==================== 日志 ====================
    public void Write(LogLevel level, string message)
    {
        // 解析是并发的，日志从工作线程回来，这里统一转回界面线程
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => Write(level, message)));
            return;
        }

        Logs.Add(new LogEntry(message, level));
        HasLogs = true;

        TrimLogs();
    }

    /// <summary>
    /// 日志上限：超过 <see cref="MaxLogEntries"/> 就从头部裁掉一批（一次裁 500 条）。
    /// 逐条删会把 ListBox 刷成幻灯片，攒一批删既省开销又不至于让列表越滚越长。
    /// </summary>
    private void TrimLogs()
    {
        if (Logs.Count <= MaxLogEntries) return;

        int over = Logs.Count - MaxLogEntries;
        int cut = Math.Min(over + 500, Logs.Count);
        for (int i = 0; i < cut; i++)
            Logs.RemoveAt(0);
    }

    // ★ 新增：网络检测工具
    private static bool IsNetworkAvailable()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>CLIPBRD_E_CANT_OPEN：剪贴板被其它进程临时占着（剪贴板监视器/远端会话/杀软常见）。</summary>
    private const int ClipbrdCantOpen = unchecked((int)0x800401D0);

    private void CopyLog()
    {
        var text = string.Join(Environment.NewLine, Logs.Select(l => l.Text));

        // 打开剪贴板是抢锁：被占时 OpenClipboard 会立刻失败（0x800401D0），
        // 对方通常几十毫秒内就放开，退避重试基本都能成，别一上来就弹窗报错。
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                Write(LogLevel.Info, "（日志已复制到剪贴板）");
                return;
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == ClipbrdCantOpen && attempt < 6)
            {
                System.Threading.Thread.Sleep(30 * (attempt + 1));
            }
            catch (Exception ex)
            {
                _dialog.Alert("复制失败：" + ex.Message);
                return;
            }
        }
    }

    private void ClearLog()
    {
        Logs.Clear();
        HasLogs = false;
    }

    // ==================== 交互 ====================
    private void Browse()
    {
        var picked = _dialog.PickFolder(HasFolder ? FolderPath : null);
        if (picked == null) return;

        FolderPath = picked;
        Write(LogLevel.Info, $"已选择文件夹：{picked}");
    }

    /// <summary>拖进来的文件夹直接作为待处理目录。</summary>
    public void AcceptDroppedFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        FolderPath = folder;
        Write(LogLevel.Info, $"已选择文件夹：{folder}");
    }

    /// <summary>首次运行且没有任何可用密钥时，引导客户自己配置（内置密钥对该服务商有效就不打扰）。</summary>
    public void MaybeFirstRunSetup()
    {
        var cfg = AiConfigStore.Resolve(AppContext.BaseDirectory);
        if (cfg.HasKey || AiClient.CanUseBuiltInKey(cfg)) return;
        OpenAiSetup(firstRun: true);
    }

    private void Cancel()
    {
        _cts?.Cancel();
        Write(LogLevel.Warning, "正在取消…（已开始的几张会跑完，之后不再生成汇总）");
    }

    // ==================== 主流程 ====================
    private async Task StartAsync()
    {
        if (!Directory.Exists(FolderPath))
        {
            _dialog.Alert("请先选择一个有效的文件夹！", "提示");
            return;
        }

        // 断网不在这里拦截：AI 不可用时降级走本地正则兜底（见下方 ai=null 分支），批次照常生成。

        var folder = FolderPath;
        Logs.Clear();
        HasLogs = false;
        IsBusy = true;
        IsProgressVisible = true;
        ProgressValue = 0;
        ProgressMaximum = 1;
        ProgressText = "";

        _cts = new CancellationTokenSource();

        try
        {
            Write(LogLevel.Info, "======================================");
            Write(LogLevel.Info, $"        {AppInfo.ProductName} v{AppInfo.Version}");
            Write(LogLevel.Info, "======================================");
            Write(LogLevel.Info, $"扫描目录：{folder}");
            Write(LogLevel.Info, $"报销人：{(string.IsNullOrWhiteSpace(Reimburser) ? "（未填写）" : Reimburser.Trim())}");
            // ★ 新增：日志里也显示报销标题
            Write(LogLevel.Info, $"报销标题：{(string.IsNullOrWhiteSpace(ReportTitle) ? "（默认）" : ReportTitle.Trim())}");

            // 生成 PDF 需要系统中文字体；缺字体时给出明确提示，而不是让它在排版阶段炸掉
            try
            {
                FontManager.Init();
            }
            catch (Exception ex)
            {
                Write(LogLevel.Error, ex.Message);
                _dialog.Alert(ex.Message, "缺少中文字体");
                return;
            }

            // 先探一下目标文件夹能不能写：识别要花钱（AI token），
            // 不能等一批票都识别完、最后写文件时才失败。
            // 但这里**不弹窗打扰**（正常软件不该每次问），只写日志；
            // 真到保存时失败会改存到兜底目录，并弹一次说明。
            if (!TryCheckWritable(folder, out var writeError))
                Write(LogLevel.Warning, writeError + "\n（继续处理，保存时会优先用原文件夹，失败则自动改存）");

            var ai = new AiClient(AiConfigStore.Resolve(AppContext.BaseDirectory), this)
            {
                ShowDebugLog = ShowAiDetail,
            };

            // 断网不阻断流程：AI 不可用时直接置空，走本地正则兜底（与无密钥 / 关闭同一降级路径），
            // 避免每张票都重试联网再回退造成长时间等待。
            if (!IsNetworkAvailable())
            {
                Write(LogLevel.Warning, "⚠ 当前未连接网络，AI 不可用，本次将使用本地正则识别。");
                Write(LogLevel.Warning, "  联网后 AI 识别精度更高；如需 AI 辅助，请连接网络后重新生成。");
                ai = null;
            }
            else if (!ai.IsEnabled)
                Write(LogLevel.Info, "提示：本次未启用 AI（未配置密钥或已在设置里关闭），只用本地正则识别；点上方「AI 设置」可填写密钥。");

            Write(LogLevel.Info, "");

            // 正则统一走 Rx 封装（带 200ms 超时保护）；Sink 只在这里注入一次，
            // 超时降级时才能把提示写进界面日志（同一模式只报一条）。
            Rx.Sink = this;
            var processor = new InvoiceBatchProcessor(this, ai);

            // 把「目录里一共几个 / 跳过几个 / 实际处理几个」都说清楚，
            // 免得客户对着文件夹数 17 个、日志写 9 个，怀疑工具漏了文件。
            var scan = processor.Scan(folder);
            var files = scan.Files;

            Write(LogLevel.Info,
                $"目录内共 {scan.AllPdfFiles.Count} 个 PDF：其中 {scan.SkippedOutputFiles.Count} 个是本工具之前生成的汇总文件（已跳过），本次待识别 {files.Count} 个");

            foreach (var skipped in scan.SkippedOutputFiles)
                Write(LogLevel.Info, $"      跳过（自身生成的汇总）：{Path.GetFileName(skipped)}");

            Write(LogLevel.Info, "");

            if (files.Count == 0)
            {
                Write(LogLevel.Warning, "这个文件夹里没有需要识别的发票 PDF。");
                _dialog.Notify("这个文件夹里没有需要识别的发票 PDF。\n（文件名以「发票汇总」开头的会被当作本工具的输出跳过）", "提示");
                return;
            }

            ProgressMaximum = Math.Max(1, files.Count);

            var progress = new Progress<BatchProgress>(p =>
            {
                ProgressValue = p.Completed;
                ProgressText = $"{p.Completed} / {p.Total}";
            });

            var summary = await processor.RunAsync(files, progress, _cts.Token).ConfigureAwait(true);

            // 并发解析的日志是异步回传到界面线程的：先让出一次调度把队列排空，
            // 否则最后一条「金额 / 税额 / 价税合计」会被排到下面的汇总块之后。
            await Dispatcher.Yield(DispatcherPriority.Background);

            WriteSummary(summary);

            if (summary.Canceled)
            {
                Write(LogLevel.Warning, "已取消，未生成汇总文件。");
                return;
            }

            if (summary.Invoices.Count == 0)
            {
                Write(LogLevel.Warning, "没有解析到有效发票，未生成汇总文件。");
                _dialog.Notify("没有解析到有效发票！", "提示");
                return;
            }

            // 历史记录始终加载：查重要用，成功后追加也要用（勾选只决定「提示」，不决定「记账」）。
            var history = SubmissionHistory.Load(out var historyError);
            if (historyError != null)
                Write(LogLevel.Warning, $"历史记录读取失败，本次不查重：{historyError}");

            // 历史查重：仅提示、不剔除。命中时写明来自哪次提交，用户自己核对是不是重复报销。
            int historyDupCount = 0;
            if (CheckHistory && historyError == null && history.Count > 0)
            {
                Write(LogLevel.Info, "");
                Write(LogLevel.Info, $"[历史查重] 对照 {history.Count} 次历史提交…");

                foreach (var inv in summary.Invoices
                             .OrderBy(i => i.Date)
                             .ThenBy(i => i.Number, StringComparer.Ordinal))
                {
                    var match = history.FindLatest(inv.Number);
                    if (match == null) continue;

                    historyDupCount++;
                    Write(LogLevel.Warning,
                        $"  ⚠ 与历史重复：发票号 {inv.Number}（上次提交于 {match.Time:yyyy-MM-dd HH:mm}，{match.Folder}）");
                }

                if (historyDupCount > 0)
                    Write(LogLevel.Warning, $"  其中 {historyDupCount} 张与历史提交重复（仅供核对，未剔除）");
            }

            // 费用合规（可选项，勾选才执行）：住宿费按地区标准核减，超标部分不计入报销。
            // 住宿行的金额直接截到「标准 × 晚数」，分类小计 / 合计 / 封面总额都按截取后的值算；
            // 核减差值记在 Invoice.Deducted 上，仅用于表尾那句「共核减 ¥X」。
            if (ExpenseCompliance)
            {
                Write(LogLevel.Info, "");
                Write(LogLevel.Info, "[费用合规] 已启用：住宿费按地区标准核减"
                    + "（北京/上海/广州/深圳/三亚 300 元/晚，其他地区 200 元/晚，超出部分不计入）");
                ComplianceChecker.Apply(summary.Invoices, this);
            }

            Write(LogLevel.Info, "");
            Write(LogLevel.Info, "正在生成汇总 PDF，请稍候...");
            ProgressText = "正在排版 PDF…";
            ProgressValue = 0;

            var outPath = ReportBuilder.CreateDefaultOutputPath(folder);
            string? savedToFallback = null;

            try
            {
                // ★ 新增：传入 ReportTitle
                await Task.Run(() => ReportBuilder.Build(outPath, summary.Invoices, Reimburser, ReportTitle, ExpenseCompliance), _cts.Token).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // 目标目录写不了（权限 / 安全软件拦截 / 程序被沙箱方式启动）。整批识别结果不能白做。
                Write(LogLevel.Warning, $"写入目标文件夹失败：{ex.Message}");

                var report = Diagnostics.BuildWriteFailureReport(folder, ex);
                foreach (var line in report.Split('\n'))
                {
                    var text = line.TrimEnd('\r');
                    if (text.Length > 0) Write(LogLevel.Warning, "      " + text);
                }

                // 兜底顺序：用户目录 → 程序目录 → TEMP，取第一个真的能写的
                var fallbackDir = FirstWritableDirectory();

                if (fallbackDir == null)
                {
                    Write(LogLevel.Error, "没有找到任何可写的兜底目录。");
                    _dialog.Alert(
                        "汇总 PDF 保存失败：目标文件夹写不进去，用户目录、程序目录、TEMP 也都写不进去。\n\n"
                        + report
                        + "\n\n这通常说明程序是以「受限/沙箱」方式启动的，"
                        + "请改成在文件资源管理器里直接双击 InvoiceTool.exe 再试。",
                        "保存失败");
                    return;
                }

                try
                {
                    Directory.CreateDirectory(fallbackDir);
                    outPath = Path.Combine(fallbackDir, Path.GetFileName(outPath));
                    Write(LogLevel.Warning, $"改存到：{fallbackDir}");

                    // ★ 新增：传入 ReportTitle
                    await Task.Run(() => ReportBuilder.Build(outPath, summary.Invoices, Reimburser, ReportTitle, ExpenseCompliance), _cts.Token).ConfigureAwait(true);
                    savedToFallback = fallbackDir;
                }
                catch (Exception ex2)
                {
                    Write(LogLevel.Error, $"改存也失败：{ex2.Message}");
                    _dialog.Alert(
                        "汇总 PDF 保存失败，改存到 " + fallbackDir + " 也没有成功。\n\n"
                        + report
                        + "\n改存失败：" + ex2.Message,
                        "保存失败");
                    return;
                }
            }

            Write(LogLevel.Success, "");
            Write(LogLevel.Success, savedToFallback == null ? "已生成汇总文件：" : "已生成汇总文件（原文件夹不可写，已改存）：");
            Write(LogLevel.Success, outPath);
            Write(LogLevel.Success, historyDupCount > 0
                ? $"处理完成！（其中 {historyDupCount} 张与历史提交重复，仅供核对，未剔除）"
                : "处理完成！");

            // 记账：取消 / 失败不记，成功必记（哪怕整批和上次一样——重跑同一文件夹是常态）。
            try
            {
                history.Append(new SubmissionRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Time = DateTime.Now,
                    Folder = folder,
                    Reimburser = Reimburser ?? "",
                    Title = ReportTitle ?? "",
                    Pdf = outPath,
                    Invoices = summary.Invoices
                        .Select(i => new SubmissionInvoice
                        {
                            Number = i.Number,
                            Date = i.Date,
                            Seller = i.SellerName,
                            Total = i.Total,
                        })
                        .ToList(),
                });
                Write(LogLevel.Info, $"已记入历史提交记录（{summary.Invoices.Count} 张，下次生成时可查重对照）。");
            }
            catch (Exception ex)
            {
                Write(LogLevel.Warning, "历史记录写入失败：" + ex.Message);
            }

            if (savedToFallback == null)
            {
                if (_dialog.Confirm($"汇总完成！是否立即打开 PDF？\n\n成功 {summary.OkCount} 张发票\n{outPath}", "成功"))
                    _dialog.OpenFile(outPath);
            }
            else
            {
                // 没能写进原文件夹：明确告诉客户文件在哪、以及下次怎么才能写回原目录
                _dialog.Notify(
                    "汇总已完成，但**没能写进发票所在文件夹**。\n\n"
                    + "文件实际保存在：\n" + outPath + "\n\n"
                    + "原因：这次程序是以「受限方式」启动的（只有程序自己所在的目录可写，"
                    + "TEMP、用户目录、发票目录都被拒绝）。\n\n"
                    + "想直接生成到发票目录，请关掉程序，用桌面上的「发票汇总工具」快捷方式"
                    + "（或到 publish 目录里双击 InvoiceTool.exe）重新运行一次。",
                    "已生成（保存位置有变）");
            }
        }
        catch (OperationCanceledException)
        {
            Write(LogLevel.Warning, "已取消。");
        }
        catch (Exception ex)
        {
            Write(LogLevel.Error, "");
            Write(LogLevel.Error, $"发生错误：{ex.Message}");
            _dialog.Alert(
                "处理过程中发生错误：\n" + ex.Message +
                "\n\n如果提示「Access is denied / 拒绝访问」，通常是文件夹权限或安全软件拦截，"
                + "可以先换一个文件夹（例如我的文档下新建一个）再试。",
                "错误");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
            IsProgressVisible = false;
            ProgressText = "";
            RefreshAiStatus();
        }
    }

    /// <summary>
    /// 开工前先试着在目标目录写个临时文件：写不了就提醒客户，
    /// 免得识别完一批发票（还花了 AI 的钱）才在最后一步失败。
    /// 只是「提醒」不是「拦截」——个别环境会误判，所以调用方允许继续。
    /// 多种探测方式都试一遍，任一成功就算可写。
    /// </summary>
    private static bool TryCheckWritable(string folder, out string error)
    {
        error = "";
        var tag = Guid.NewGuid().ToString("N")[..8];
        Exception? last = null;

        // 1) 普通文件名（最接近真实输出）
        // 2) 点号开头的隐藏式文件名（个别过滤驱动对两者策略不同）
        foreach (var name in new[] { $"发票汇总_写权限测试_{tag}.tmp", $".invoicetool-write-test-{tag}.tmp" })
        {
            var probe = Path.Combine(folder, name);
            try
            {
                File.WriteAllText(probe, "test");
                try { File.Delete(probe); } catch { /* 删不掉也不影响使用 */ }
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        // 3) 建子目录（有些策略只拦文件不拦目录，反之亦然）
        try
        {
            var sub = Path.Combine(folder, $"invoicetool-write-test-{tag}");
            Directory.CreateDirectory(sub);
            try { Directory.Delete(sub); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            last = ex;
        }

        error = "写入测试没有通过：" + folder
              + "\n最后一次错误：" + (last?.GetType().Name ?? "未知") + " - " + (last?.Message ?? "");
        return false;
    }

    /// <summary>
    /// 兜底输出目录：用户目录 → 程序目录 → TEMP，返回第一个真的能写的。
    /// 程序被沙箱方式启动时只有「程序目录」可写，所以这一项必须有。
    /// </summary>
    private static string? FirstWritableDirectory()
    {
        var candidates = new List<string>();

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
            candidates.Add(Path.Combine(local, "InvoiceTool", "output"));

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "output"));
        candidates.Add(Path.Combine(Path.GetTempPath(), "InvoiceTool-output"));

        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, $".w-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "x");
                try { File.Delete(probe); } catch { }
                return dir;
            }
            catch
            {
                // 下一个
            }
        }

        return null;
    }

    /// <summary>
    /// 用 explorer.exe 重新启动自己：父进程变成资源管理器，完整性级别回到 Medium，
    /// 于是就能正常写发票目录了。启动入口是 cmd / 终端 / 沙箱时用这个自救。
    /// </summary>
    private void RestartNormally()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                Write(LogLevel.Error, "拿不到程序路径，无法自动重启。");
                return;
            }

            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{exe}\"")
                {
                    UseShellExecute = true,
                });

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Write(LogLevel.Error, "自动重启失败：" + ex.Message + "（请手动到资源管理器里双击 InvoiceTool.exe）");
        }
    }

    private void WriteSummary(BatchSummary summary)
    {
        int processed = summary.OkCount + summary.DuplicateCount + summary.NotInvoiceCount
                      + summary.ScannedCount + summary.LowScoreCount + summary.MultiNumberCount + summary.ErrorCount;

        Write(LogLevel.Info, "");
        Write(LogLevel.Info, "======================================");
        Write(LogLevel.Info, $"本次处理 {processed} 个文件（不含跳过的历史汇总文件）：");
        Write(LogLevel.Info, $"  成功：{summary.OkCount}   非发票：{summary.NotInvoiceCount}   扫描件：{summary.ScannedCount}");
        Write(LogLevel.Info, $"  特征不足：{summary.LowScoreCount}   疑似汇总表（按内容判断）：{summary.MultiNumberCount}   读取失败：{summary.ErrorCount}");
        if (summary.DuplicateCount > 0)
            Write(LogLevel.Info, $"  重复跳过（发票号重复）：{summary.DuplicateCount}");

        // 本次 Token 消耗和费用（按服务商指导价估算，仅供参考）
        long prompt = summary.PromptTokens;
        long completion = summary.CompletionTokens;

        Write(LogLevel.Info, "======================================");
        Write(LogLevel.Info, "[AI 消耗统计]");
        if (summary.TotalTokens == 0)
        {
            Write(LogLevel.Info, "  本次未产生 AI 调用（或调用失败回退正则）。");
        }
        else
        {
            Write(LogLevel.Info, $"  输入 Tokens：{prompt:N0}");
            Write(LogLevel.Info, $"  输出 Tokens：{completion:N0}");
            Write(LogLevel.Info, $"  总计 Tokens：{summary.TotalTokens:N0}");
            Write(LogLevel.Info, $"  预估费用：￥{summary.EstimatedCost:F4} 元");
        }
        Write(LogLevel.Info, "======================================");
    }

    // ==================== AI 设置 ====================
    private void ResetAi()
    {
        if (!_dialog.Confirm(
                "将清空本机已保存的 AI 配置（注册表 + config.txt 中的服务商 / 密钥 / 模型），并重新引导设置。\n\n确定继续？",
                "重置 AI 配置", warning: true))
            return;

        AiConfigStore.ClearAll(AppContext.BaseDirectory, out var cleared, out var errors);

        Write(LogLevel.Warning, "======================================");
        Write(LogLevel.Warning, "[AI] 已重置配置" + (cleared.Count > 0 ? "：" + string.Join("、", cleared) : "（未找到已保存的配置）"));
        if (errors.Count > 0)
            Write(LogLevel.Error, "[AI] 部分清除失败：" + string.Join("；", errors));
        Write(LogLevel.Warning, "======================================");

        RefreshAiStatus();
        OpenAiSetup(firstRun: true); // 重新引导设置
    }

    private void OpenAiSetup(bool firstRun)
    {
        var cfg = AiConfigStore.Resolve(AppContext.BaseDirectory);
        var result = AiSetupWindow.ShowSetupDialog(cfg, AppContext.BaseDirectory, firstRun,
            Application.Current?.MainWindow);

        if (result == null)
        {
            if (firstRun)
            {
                Write(LogLevel.Info, "未配置 AI 密钥，本次将使用本地正则识别。");
                Write(LogLevel.Info, "想要更准的识别，随时点上方「AI 设置」填写自己的 API Key。");
            }
            RefreshAiStatus();
            return;
        }

        RefreshAiStatus();

        Write(LogLevel.Info, "======================================");
        Write(LogLevel.Success, $"[AI] 配置已保存：{AiProviders.Find(result.Provider).ShortName} / {result.Model}");
        if (result.HasKey)
            Write(LogLevel.Info, $"     密钥来源：{result.Source}");
        Write(LogLevel.Info, "======================================");

        if (!result.HasKey && !AiClient.CanUseBuiltInKey(result))
            Write(LogLevel.Warning, "[AI] 注意：AI 目前是关闭的或缺少密钥，本次仍用本地正则识别。"
                                  + "（内置密钥只对 DeepSeek 官方接口生效）");
    }

    /// <summary>刷新底部状态栏中的 AI 状态。</summary>
    public void RefreshAiStatus()
    {
                if (!IsNetworkAvailable())
        {
            AiStatusText = "AI：未联网（请连接网络后使用）";
            AiStatusLevel = LogLevel.Warning;
            return;
        }
        var cfg = AiConfigStore.Resolve(AppContext.BaseDirectory);
        bool builtIn = AiClient.CanUseBuiltInKey(cfg);
        bool hasKey = cfg.HasKey || builtIn;
        string source = cfg.HasKey ? cfg.Source : "内置";

        if (!cfg.Enabled)
        {
            AiStatusText = "AI：已关闭（仅本地正则，不联网）";
            AiStatusLevel = LogLevel.Warning;
        }
        else if (!hasKey)
        {
            AiStatusText = "AI：未配置密钥（仅本地正则）　→ 点「AI 设置」填写";
            AiStatusLevel = LogLevel.Warning;
        }
        else
        {
            AiStatusText = $"AI：{AiProviders.Find(cfg.Provider).ShortName} / {cfg.Model}　密钥来自{source}";
            AiStatusLevel = LogLevel.Success;
        }
    }

    private void UpdateCommands()
    {
        BrowseCommand.RaiseCanExecuteChanged();
        StartCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        AiSettingsCommand.RaiseCanExecuteChanged();
        ResetAiCommand.RaiseCanExecuteChanged();
        CopyLogCommand.RaiseCanExecuteChanged();
        ClearLogCommand.RaiseCanExecuteChanged();
    }
}



}

