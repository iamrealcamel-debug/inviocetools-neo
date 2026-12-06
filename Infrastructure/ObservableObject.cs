// Infrastructure/ObservableObject.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== ObservableObject.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.ComponentModel;
    using System.Runtime.CompilerServices;

/// <summary>轻量 MVVM 基类：属性变更通知。</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
}

