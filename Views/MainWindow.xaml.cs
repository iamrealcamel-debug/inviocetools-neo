using System.Collections.Specialized;
using System.IO;
using System.Windows;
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
        // 没配过密钥就引导客户配置；有内置密钥时不打扰
        _viewModel.MaybeFirstRunSetup();
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _viewModel.Logs.Count == 0) return;

        // 新行总是滚到可见位置（和旧版 ScrollToCaret 的行为一致）
        LogList.ScrollIntoView(_viewModel.Logs[^1]);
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
