// Services/DialogService.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== DialogService.cs ====================
namespace InvoiceTool.Services
{
    using System.Diagnostics;
    using System.IO;
    using System.Windows;
    using Microsoft.Win32;

/// <summary>
/// 界面上的「外壳交互」：选文件夹、弹提示、开浏览器、开文件。
/// 抽成接口是为了让 ViewModel 不直接依赖 MessageBox —— 也方便以后换成自定义对话框。
/// </summary>
public interface IDialogService
{
    /// <summary>选一个文件夹；用户取消返回 null。</summary>
    string? PickFolder(string? initialFolder = null);

    /// <summary>提示信息。</summary>
    void Notify(string message, string title = "提示");

    /// <summary>错误提示。</summary>
    void Alert(string message, string title = "错误");

    /// <summary>是 / 否确认，返回是否点了「是」。</summary>
    bool Confirm(string message, string title = "确认", bool warning = false);

    void OpenUrl(string url);

    void OpenFile(string path);
}

public sealed class DialogService : IDialogService
{
    public string? PickFolder(string? initialFolder = null)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "请选择存放发票 PDF 的文件夹",
            Multiselect = false,
        };

        if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
            dialog.InitialDirectory = initialFolder;

        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public void Notify(string message, string title = "提示")
        => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    public void Alert(string message, string title = "错误")
        => Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);

    public bool Confirm(string message, string title = "确认", bool warning = false)
        => Show(message, title, MessageBoxButton.YesNo,
                warning ? MessageBoxImage.Warning : MessageBoxImage.Question) == MessageBoxResult.Yes;

    public void OpenUrl(string url) => Shell(url);

    public void OpenFile(string path) => Shell(path);

    private static Window? Owner
    {
        get
        {
            var w = Application.Current?.MainWindow;
            return w is { IsLoaded: true } ? w : null;
        }
    }

    private static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage icon)
    {
        var owner = Owner;
        return owner != null
            ? MessageBox.Show(owner, message, title, buttons, icon)
            : MessageBox.Show(message, title, buttons, icon);
    }

    private static void Shell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Show("打开失败：" + ex.Message + "\n\n" + target, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
}

