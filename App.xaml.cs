using System.Windows;
using System.Windows.Threading;
using InvoiceTool.Core;
using InvoiceTool.Infrastructure;
using InvoiceTool.Services;
using InvoiceTool.ViewModels;
using InvoiceTool.Views;

namespace InvoiceTool;

public partial class App : Application
{
    private static bool _crashDialogShown;   // ★ 新增：防连环弹窗

    static App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Crash(e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Crash(e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppLog.Startup(AppInfo.Version);
        AppLog.Info("[环境] " + Diagnostics.EnvironmentLine());

        if (e.Args.Any(a => a.Equals("--diagnose", StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(
                Diagnostics.BuildReport(),
                $"InvoiceTool 环境诊断 v{AppInfo.Version}（Ctrl+C 可复制）",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        ThemeManager.Apply(ThemeManager.ResolveStartupTheme(e.Args));

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try { FontManager.Init(); }
        catch { }

        var viewModel = new MainViewModel(new DialogService());
        var window = new MainWindow(viewModel);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = AppLog.Crash(e.Exception);

        // ★ 新增：同一个进程里只弹一次错误框，后续异常只记日志。
        // 滚动日志、布局刷新时 VirtualizingStackPanel 可能连续抛几十次，
        // 不加这道锁会「弹窗风暴」——一个接一个根本关不掉。
        if (!_crashDialogShown)
        {
            _crashDialogShown = true;
            bool windowAlive = MainWindow is { IsLoaded: true };

            MessageBox.Show(
                "程序遇到了未处理的错误，本次操作已中断：\n\n"
                + e.Exception.Message
                + (windowAlive ? "" : "\n\n程序将退出。")
                + "\n\n日志：" + (logPath ?? AppLog.LogFile ?? "（无法写入日志）"),
                "出错了",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            if (!windowAlive) Shutdown(1);
        }

        e.Handled = true;
    }
}