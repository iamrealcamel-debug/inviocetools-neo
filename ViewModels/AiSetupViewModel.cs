// ViewModels/AiSetupViewModel.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== AiSetupViewModel.cs ====================
namespace InvoiceTool.ViewModels
{
    using System.Windows.Input;
    using InvoiceTool.Core;
    using InvoiceTool.Infrastructure;
    using InvoiceTool.Services;

/// <summary>
/// 「AI 设置」窗口：选服务商 → 填密钥 → 测试 → 选择保存到注册表 / config.txt。
/// 和 WinForms 版的行为保持一致，只是把表单状态搬到了 ViewModel 里。
/// </summary>
public sealed class AiSetupViewModel : ObservableObject
{
    private readonly IDialogService _dialog;
    private readonly string _baseDir;
    private bool _loading;

    private AiProviderInfo _selectedProvider;
    private string _apiBase = "";
    private string _model = "";
    private string _apiKey = "";
    private bool _showKey;
    private bool _enableAi = true;
    private bool _saveToRegistry = true;
    private bool _saveToFile;
    private string _hintText = "";
    private string _keyLinkText = "";
    private bool _hasKeyPage;
    private string _testMessage = "";
    private LogLevel _testLevel = LogLevel.Info;
    private bool _isTesting;

    public AiSetupViewModel(IDialogService dialog, AiConfig current, string baseDir, bool firstRun)
    {
        _dialog = dialog;
        _baseDir = baseDir;
        IsFirstRun = firstRun;
        _selectedProvider = AiProviders.All[0];

        TestCommand = new AsyncRelayCommand(TestAsync, () => !IsTesting);
        SaveCommand = new RelayCommand(Save);
        OpenKeyPageCommand = new RelayCommand(OpenKeyPage);

        LoadFrom(current);
    }

    /// <summary>保存成功（true）或用户放弃（false）。</summary>
    public event Action<bool>? RequestClose;

    public bool IsFirstRun { get; }

    public string WindowTitle => IsFirstRun ? "首次使用 · 配置 AI 识别" : "AI 设置";

    public string HeaderText => IsFirstRun ? "先配置一个 AI，识别会更准" : "AI 识别设置";

    public string DescriptionText => IsFirstRun
        ? "本工具用大模型把发票 PDF 里的文字整理成结构化数据。AI 由客户自己提供：选服务商 → 粘贴自己的 API Key → 保存；密钥只存在本机。"
        : "换服务商、换密钥或改保存位置，改完点「保存」立即生效，不用重启程序。";

    public IReadOnlyList<AiProviderInfo> Providers => AiProviders.All;

    public AiProviderInfo SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (!SetProperty(ref _selectedProvider, value) || value == null) return;
            if (_loading) return;
            ApplyProviderDefaults(value);
        }
    }

    public string ApiBase
    {
        get => _apiBase;
        set => SetProperty(ref _apiBase, value);
    }

    public string Model
    {
        get => _model;
        set => SetProperty(ref _model, value);
    }

    public string ApiKey
    {
        get => _apiKey;
        set
        {
            if (!SetProperty(ref _apiKey, value)) return;
            OnPropertyChanged(nameof(HasApiKey));
        }
    }

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>显示明文密钥。</summary>
    public bool ShowKey
    {
        get => _showKey;
        set
        {
            if (!SetProperty(ref _showKey, value)) return;
            OnPropertyChanged(nameof(IsKeyHidden));
        }
    }

    public bool IsKeyHidden => !ShowKey;

    public bool EnableAi
    {
        get => _enableAi;
        set => SetProperty(ref _enableAi, value);
    }

    public bool SaveToRegistry
    {
        get => _saveToRegistry;
        set => SetProperty(ref _saveToRegistry, value);
    }

    public bool SaveToFile
    {
        get => _saveToFile;
        set => SetProperty(ref _saveToFile, value);
    }

    public string HintText
    {
        get => _hintText;
        private set => SetProperty(ref _hintText, value);
    }

    public string KeyLinkText
    {
        get => _keyLinkText;
        private set => SetProperty(ref _keyLinkText, value);
    }

    public bool HasKeyPage
    {
        get => _hasKeyPage;
        private set => SetProperty(ref _hasKeyPage, value);
    }

    public string TestMessage
    {
        get => _testMessage;
        private set => SetProperty(ref _testMessage, value);
    }

    public LogLevel TestLevel
    {
        get => _testLevel;
        private set => SetProperty(ref _testLevel, value);
    }

    public bool IsTesting
    {
        get => _isTesting;
        private set
        {
            if (!SetProperty(ref _isTesting, value)) return;
            TestCommand.RaiseCanExecuteChanged();
        }
    }

    public string RegistryPathText => AiConfigStore.RegistryFullPath;

    public string ConfigPathText => ShortPath(AiConfigStore.ConfigFile(_baseDir), 62);

    public AsyncRelayCommand TestCommand { get; }

    public RelayCommand SaveCommand { get; }

    public RelayCommand OpenKeyPageCommand { get; }

    /// <summary>保存成功后的配置；null 表示用户取消。</summary>
    public AiConfig? Result { get; private set; }

    // ==================== 数据进出 ====================
    private void LoadFrom(AiConfig cfg)
    {
        _loading = true;
        SelectedProvider = AiProviders.Find(cfg.Provider);
        _loading = false;

        ApiBase = cfg.ApiBase;
        Model = cfg.Model;
        ApiKey = cfg.ApiKey;
        EnableAi = cfg.Enabled;

        // 注册表默认勾上；如果原来就是从 config.txt 读的，再把文件也勾上
        SaveToRegistry = true;
        SaveToFile = cfg.Source == AiConfigStore.ConfigFileName;

        UpdateProviderUi();

        if (cfg.HasKey)
            SetTest(LogLevel.Info, $"已读取现有配置（密钥来自{cfg.Source}），可直接改完保存，或先点「测试连接」验证。");
    }

    private void ApplyProviderDefaults(AiProviderInfo p)
    {
        ApiBase = p.ApiBase;
        Model = p.Model;
        ApiKey = ""; // 换了服务商，旧密钥一般不通用
        UpdateProviderUi();
        SetTest(LogLevel.Info, p.KeyOptional
            ? "本地模型可以不填密钥，直接点「测试连接」试试。"
            : "选择服务商后会自动填好接口地址和模型，只需要粘贴自己的 API Key。");
    }

    private void UpdateProviderUi()
    {
        var p = SelectedProvider;
        if (p == null) return;

        HintText = p.Hint;
        HasKeyPage = !string.IsNullOrEmpty(p.KeyUrl);
        KeyLinkText = HasKeyPage ? $"没有密钥？点此打开 {p.ShortName} 的密钥申请页 →" : "";
    }

    private void OpenKeyPage()
    {
        var url = SelectedProvider?.KeyUrl;
        if (!string.IsNullOrEmpty(url)) _dialog.OpenUrl(url);
    }

    private void SetTest(LogLevel level, string message)
    {
        TestLevel = level;
        TestMessage = message;
    }

    /// <summary>路径太长时保留末尾，前面用 … 省略。</summary>
    private static string ShortPath(string path, int maxChars)
        => path.Length <= maxChars ? path : "…" + path[^Math.Max(1, maxChars - 1)..];

    // ==================== 校验 / 测试 / 保存 ====================
    private bool Validate(out AiConfig cfg, out string error)
    {
        var prov = SelectedProvider ?? AiProviders.All[0];
        var apiBase = ApiBase?.Trim() ?? "";
        var model = Model?.Trim() ?? "";
        var key = ApiKey?.Trim() ?? "";

        cfg = new AiConfig();
        error = "";

        if (apiBase.Length == 0 ||
            !Uri.TryCreate(apiBase, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "接口地址不正确，应形如 https://api.deepseek.com/v1";
            return false;
        }

        if (model.Length == 0)
        {
            error = "请填写模型名称，例如 deepseek-chat";
            return false;
        }

        cfg.Provider = prov.Id;
        cfg.ApiBase = apiBase.TrimEnd('/');

        // 空密钥只在两种情况下允许：本地模型（KeyOptional），或者 DeepSeek 官方地址（吃内置密钥）。
        // 选了别家服务商、或把 DeepSeek 的地址改成中转，就必须自己填 Key——内置 key 不外发。
        if (key.Length == 0 && !prov.KeyOptional && !AiClient.CanUseBuiltInKey(cfg))
        {
            error = prov.Id == "deepseek"
                ? "请填写 API Key（接口地址改成中转后，内置密钥不再生效）"
                : $"请填写 {prov.ShortName} 的 API Key";
            return false;
        }

        cfg.Model = model;
        cfg.ApiKey = key;
        cfg.Enabled = EnableAi;
        return true;
    }

    private async Task TestAsync()
    {
        if (!Validate(out var cfg, out var error))
        {
            SetTest(LogLevel.Error, error);
            return;
        }

        IsTesting = true;
        SetTest(LogLevel.Info, "正在连接，请稍候…（最多 30 秒）");

        var baseUrl = cfg.ApiBase;
        var model = cfg.Model;
        var key = cfg.ApiKey;

        var (ok, message) = await Task.Run(() =>
        {
            var r = AiClient.TestConnection(baseUrl, model, key, out var m, cfg.Provider);
            return (r, m);
        }).ConfigureAwait(true);

        IsTesting = false;
        SetTest(ok ? LogLevel.Success : LogLevel.Error, message);
    }

    private void Save()
    {
        if (!Validate(out var cfg, out var error))
        {
            _dialog.Alert(error, "请检查");
            return;
        }

        bool toRegistry = SaveToRegistry;
        bool toFile = SaveToFile;

        if (!toRegistry && !toFile)
        {
            _dialog.Alert("请至少勾选一个保存位置（注册表或 config.txt）。", "请检查");
            return;
        }

        var errors = new List<string>();
        var savedTo = new List<string>();

        if (toRegistry)
        {
            try
            {
                AiConfigStore.SaveRegistry(cfg);
                savedTo.Add("注册表");
            }
            catch (Exception ex)
            {
                errors.Add("写入注册表失败：" + ex.Message);
            }
        }

        if (toFile)
        {
            try
            {
                AiConfigStore.SaveFile(_baseDir, cfg);
                savedTo.Add(AiConfigStore.ConfigFile(_baseDir));
            }
            catch (Exception ex)
            {
                errors.Add("写入 config.txt 失败：" + ex.Message
                           + "\n（程序目录没有写权限时，可只勾选注册表）");
            }
        }

        if (savedTo.Count == 0)
        {
            _dialog.Alert(string.Join("\n\n", errors), "保存失败");
            return;
        }

        cfg.Source = toRegistry ? "注册表" : AiConfigStore.ConfigFileName;
        Result = cfg;

        if (errors.Count > 0)
            _dialog.Notify("已保存到：" + string.Join("、", savedTo) + "\n\n" + string.Join("\n\n", errors), "部分保存成功");

        RequestClose?.Invoke(true);
    }
}
}
