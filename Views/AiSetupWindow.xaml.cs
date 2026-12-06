using System.ComponentModel;
using System.Windows;
using InvoiceTool.Core;
using InvoiceTool.Services;
using InvoiceTool.ViewModels;
using Wpf.Ui.Controls;

namespace InvoiceTool.Views;

public partial class AiSetupWindow : FluentWindow
{
    private AiSetupViewModel? _viewModel;

    public AiSetupWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>以模态方式打开设置窗口；返回保存后的配置，取消返回 null。</summary>
    public static AiConfig? ShowSetupDialog(AiConfig current, string baseDir, bool firstRun, Window? owner)
    {
        var viewModel = new AiSetupViewModel(new DialogService(), current, baseDir, firstRun);
        var window = new AiSetupWindow { DataContext = viewModel };

        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        viewModel.RequestClose += ok =>
        {
            if (ok) window.DialogResult = true;
            else window.Close();
        };

        return window.ShowDialog() == true ? viewModel.Result : null;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = e.NewValue as AiSetupViewModel;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            KeyBox.Password = _viewModel.ApiKey;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AiSetupViewModel.ApiKey)) return;
        if (_viewModel == null) return;

        // 服务商切换时 ViewModel 会清空密钥，这里把密码框同步过来
        if (KeyBox.Password != _viewModel.ApiKey) KeyBox.Password = _viewModel.ApiKey;
    }

    private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        if (_viewModel.ApiKey != KeyBox.Password) _viewModel.ApiKey = KeyBox.Password;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
