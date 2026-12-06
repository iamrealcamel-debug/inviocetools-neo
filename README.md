# 差旅费发票整理汇总工具

一个 Windows 桌面程序：把一堆发票 PDF 批量解析成结构化数据，按报销规则做费用合规检查，
最后排版生成一份汇总 PDF（封面 + 明细表 + 影像附页）。

| | |
| --- | --- |
| 框架 | .NET 8（`net8.0-windows`）+ WPF，控件库用 [WPF-UI](https://github.com/lepoco/wpfui) |
| 语言 | C#，开启 `ImplicitUsings` / `Nullable` |
| 平台 | Windows 10 / 11 x64（程序集级 `[assembly: SupportedOSPlatform("windows")]` 声明，见 `Core/ILogSink.cs`） |
| 界面语言 | 简体中文 |

## 仓库信息

| | |
| --- | --- |
| 仓库 | <https://github.com/iamrealcamel-debug/inviocetools-neo> |
| 分支 | `main` |
| 版本号 | `2.3.2` —— 唯一来源是 `InvoiceTool.csproj` 里的 `<Version>`，标题栏和日志都读它 |
| 源码规模 | 29 个 `.cs` / `.xaml` 文件，约 5500 行 |

## 项目结构

SDK 风格项目会自动收录子目录下的所有 `.cs`，**新增文件不需要改 `.csproj`**。

```
InvoiceTool/
├── InvoiceTool.csproj          项目文件（net8.0-windows + WPF + 5 个 NuGet 包）
├── App.xaml / App.xaml.cs      应用入口：全局异常、主题、字体、创建主窗口
├── app.ico
│
├── Core/                       业务核心 —— 12 个文件
│   ├── ILogSink.cs                日志接口、级别、扩展方法
│   ├── Invoice.cs                 发票数据模型
│   ├── ParseResult.cs             单个 PDF 的解析结论（Ok / Scanned / LowScore …）
│   ├── AiProviders.cs             内置服务商目录（DeepSeek / 通义 / Kimi / 智谱 …）
│   ├── AiConfig.cs                一份解析后的 AI 配置
│   ├── AiConfigStore.cs           AI 配置读写（注册表 + config.txt）
│   ├── AiClient.cs                AI HTTP 调用、提示词、返回解析
│   ├── InvoiceParser.cs           发票字段识别（特征评分 + 本地正则）
│   ├── ComplianceChecker.cs       费用合规检查（住宿晚数 / 标准）
│   ├── FontManager.cs             PDF 字体加载
│   ├── ReportBuilder.cs           汇总 PDF 排版（封面 / 明细表 / 影像附页 / 页脚）
│   └── InvoiceBatchProcessor.cs   批处理流程与进度回调
│
├── Infrastructure/             基础设施 —— 8 个文件
│   ├── AppInfo.cs                程序集版本、构建日期
│   ├── ObservableObject.cs       MVVM 属性变更通知基类
│   ├── Commands.cs               ICommand 实现
│   ├── Converters.cs             WPF 值转换器
│   ├── UiSettings.cs             界面设置持久化
│   ├── AppLog.cs                 日志落盘与崩溃记录
│   ├── Diagnostics.cs            环境诊断报告（`--diagnose`）
│   └── ThemeManager.cs           浅色 / 深色主题切换
│
├── Services/
│   └── DialogService.cs          对话框服务（打开 / 保存 / 提示）
│
├── ViewModels/
│   ├── MainViewModel.cs          主窗口 ViewModel（693 行，最大的单文件）
│   └── AiSetupViewModel.cs       AI 配置向导 ViewModel
│
├── Views/                       窗口，x:Class 均为 InvoiceTool.Views.*
│   ├── MainWindow.xaml(.cs)      主窗口（拖放、选目录、报销人、日志、进度）
│   └── AiSetupWindow.xaml(.cs)   AI 配置向导
│
└── build.bat / build.ps1        目录发布脚本（带 zip 打包）
    Publish.bat                  单文件发布脚本 → D:\publish-single-test\
    check-label.bat              检查文件/目录的完整性标签（拖放使用）
```

## 怎么编译

```bat
dotnet build InvoiceTool.csproj -c Release
```

## 怎么发布

两种发布方式都**实测可用**，按需要挑一种。

### 方式一：目录发布（`build.bat`）

```bat
build.bat          :: 完整发布：自包含 win-x64，解压双击即可运行，无需装 .NET
build.bat fast     :: 快速发布：依赖目标机器的 .NET 8 Desktop Runtime，体积小很多
```

产物：

```
publish\                            发布目录
InvoiceTool-v<版本>-win-x64.zip     打包好的分发文件
```

手动等价命令：

```bat
dotnet publish InvoiceTool.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=false -o publish
```

适合分发给别人：体积小，出问题可以只替换其中某个 DLL。

### 方式二：单文件发布（`Publish.bat`）

```bat
Publish.bat
```

把整个程序打成**一个 `InvoiceTool.exe`**，输出到 D 盘：

```
D:\publish-single-test\<时间戳>\InvoiceTool.exe
```

- 时间戳形如 `20261206-204929`，每次发布新建一个目录，**不会覆盖**上一次的产物
- 目录里只有 `InvoiceTool.exe`（约 170 MB）和 `InvoiceTool.pdb`，拷走 exe 这一个文件就能跑
- 实际参数：

  ```bat
  dotnet publish -c Release -r win-x64 --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeAllContentForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=false ^
    -o D:\publish-single-test\<时间戳>
  ```

- `EnableCompressionInSingleFile=false`：不压缩，代价是体积大，换来启动时不额外解压
- `IncludeAllContentForSelfExtract=true`：所有内容打进 exe，首运行时解压到 `%TEMP%\.net`（单文件自包含的正常机制）
- `--self-contained true`：目标机器不需要装 .NET

适合"一个文件扔过去就能跑"的场景，代价是体积比目录发布大不少。

> 早期版本担心单文件模式会在 `%TEMP%\.net` 解压原生库、被部分机器的安全软件拦下，
> **经实测该模式可以正常使用**，两种方式按需选择即可。

## 常见改动位置

| 想改什么 | 去哪找 |
| --- | --- |
| 汇总 PDF 封面排版（标题、信息区、报销人/购买方/合计） | `Core/ReportBuilder.cs` → `DrawCoverHeader` / `DrawMeta` |
| 明细表列宽、表头、金额格式 | `Core/ReportBuilder.cs` → `DrawInvoiceTable` |
| 页脚（生成时间、页码、Confidential） | `Core/ReportBuilder.cs` → `DrawFooters` |
| 影像附页（发票截图嵌入） | `Core/ReportBuilder.cs` → 影像附页小节 |
| 发票字段识别规则 / 正则 | `Core/InvoiceParser.cs` |
| AI 提示词与返回解析 | `Core/AiClient.cs` |
| 支持的服务商列表 | `Core/AiProviders.cs` |
| AI 配置存到哪里（注册表 / config.txt） | `Core/AiConfigStore.cs` |
| 费用合规检查规则 | `Core/ComplianceChecker.cs` |
| 批处理流程、并发、进度回调 | `Core/InvoiceBatchProcessor.cs` |
| 界面布局 | `Views/MainWindow.xaml` / `Views/AiSetupWindow.xaml` |
| 按钮行为、日志文案、保存兜底逻辑 | `ViewModels/MainViewModel.cs` |
| 主界面「报销人」输入框 | `Views/MainWindow.xaml`（第 1 张卡片第 2 行）+ `MainViewModel` 的 `Reimburser` 属性 |
| 日志 / 主题 / 窗口设置 | `Infrastructure/AppLog.cs`、`ThemeManager.cs`、`UiSettings.cs` |
| 崩溃弹窗、诊断报告 | `App.xaml.cs`、`Infrastructure/Diagnostics.cs` |

## 版本

`InvoiceTool.csproj` 里的 `<Version>` 是唯一版本号来源。
`build.ps1` 会读它来命名 zip，`Infrastructure/AppInfo.cs` 读它显示在标题栏和日志抬头。
