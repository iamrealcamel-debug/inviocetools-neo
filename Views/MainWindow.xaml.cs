using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using InvoiceTool.ViewModels;
using Wpf.Ui.Controls;

namespace InvoiceTool.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.Logs.CollectionChanged += OnLogsChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 没配过密钥就引导客户配置；内置密钥对当前服务商有效时不打扰
        _viewModel.MaybeFirstRunSetup();
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _viewModel.Logs.Count == 0) return;

        // 不能在 CollectionChanged 里同步 ScrollIntoView：此刻 ListBox 的 ItemContainerGenerator
        // 还没处理完这次变更，一旦前面刚 Clear 过（开始生成 / 清空日志）紧接着又 Add，
        // 就会抛 InvalidOperationException「某个 ItemsControl 与它的项源不一致」。
        // 排到 Background 优先级，等这一轮布局结束再滚（连续追加多行时也只会真正滚最后一次）。
        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(ScrollLogsToEnd), DispatcherPriority.Background);
    }

    /// <summary>把日志列表滚到最后一行（UI 线程、布局完成后调用）。</summary>
    private void ScrollLogsToEnd()
    {
        if (!LogList.IsLoaded) return;
        if (_viewModel.Logs.Count == 0) return;
        if (LogList.Items.Count == 0) return;

        var last = _viewModel.Logs[^1];
        if (LogList.Items.Contains(last))
            LogList.ScrollIntoView(last);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;

        // 拖入的可能是文件，取它所在的文件夹
        var folder = Directory.Exists(paths[0]) ? paths[0] : Path.GetDirectoryName(paths[0]);
        if (string.IsNullOrEmpty(folder)) return;

        _viewModel.AcceptDroppedFolder(folder);
    }
}
