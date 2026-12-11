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
| 版本号 | `2.4.1` —— 唯一来源是 `InvoiceTool.csproj` 里的 `<Version>`，标题栏和日志都读它 |
| 源码规模 | 30 个 `.cs` / `.xaml` 文件，约 6000 行 |

## 识别流程（三层）

```
扫描目录（跳过自己生成的「发票汇总_*.pdf」）
    ↓
同名副本预去重（xxx - 副本 / xxx (1) / xxx - Copy，不调 AI）
    ↓
本地解析：PdfPig 抽文本 → 特征评分 → 正则抽字段
    ↓ 正则失败或票面信息不全
AI 识别（单张一次调用，最多 3 次尝试）
    ↓ 仍失败
回退正则结果 / 计为读取失败
    ↓
按发票号去重 → 合规检查 → 生成汇总 PDF
```

### AI 识别要点

| 项 | 现状 |
| --- | --- |
| 服务商 | DeepSeek、小米 MiMo、通义千问、Kimi、智谱、硅基流动、OpenAI、自定义/本地（OpenAI 兼容） |
| 并发 | 走 AI 时上限 4（CPU 核数不再放大），纯正则模式按 CPU×2 最高 6 |
| 重试 | 最多 3 次；503 等 3 秒，其它可重试错误 1 秒；超时按 2 秒 / 5 秒退避后**仍重试**（成功率优先，日志会提示可能重复计费） |
| 思考模式 | 小米 MiMo、DeepSeek 显式关闭（`thinking.type=disabled`），发票字段抽取不需要推理链 |
| 逐张日志 | 每次调用打印 `输入 / 输出 / 思考 / 耗时`，纯本地输出，不产生 API 费用 |
| 密钥 | **不内置任何密钥**，由用户在「AI 设置」里自填；注册表走 DPAPI 加密，`config.txt` 为明文 |

### 本地正则兜底（AI 不可用时）

断网、未配密钥或 AI 关闭时，自动降级走本地正则，**不弹窗拦截、批次照常生成**；规则要点：

| 项 | 兜底口径 |
| --- | --- |
| 金额 | 只认 `¥/￥` 锚点；按「不含税 + 税额 ≈ 价税合计（偏差 ≤ 0.02）」三元组定位 G/A/T；校验不过再走标签定位 / 最大值兜底；最后反算校正税率 |
| 税率 | 仅取 0–17 的合法百分比；不征税 / 免税 / 零税率记 0 |
| 号码 | 标签优先；兜底 20+ 位，排除银行 / 账号 / 开户上下文与 91–94 开头的税号粘年串 |
| 名称 | 抽到表头串 / 标签碎片（项目名称、规格型号、购买方信息…）即判不可靠：购销方置空，明细表与影像附页标注「（单位待核 · 见本页发票影像）」，不输出脏文本 |

## 项目结构

SDK 风格项目会自动收录子目录下的所有 `.cs`，**新增文件不需要改 `.csproj`**。

```
InvoiceTool/
├── InvoiceTool.csproj          项目文件（net8.0-windows + WPF + 5 个 NuGet 包）
├── App.xaml / App.xaml.cs      应用入口：全局异常、主题、字体、创建主窗口
├── app.ico
│
├── Core/                       业务核心 —— 13 个文件
│   ├── ILogSink.cs                日志接口、级别、扩展方法
│   ├── Invoice.cs                 发票数据模型
│   ├── ParseResult.cs             单个 PDF 的解析结论（Ok / Scanned / LowScore …）
│   ├── AiProviders.cs             内置服务商目录 + 计费单价表
│   ├── AiConfig.cs                一份解析后的 AI 配置
│   ├── AiConfigStore.cs           AI 配置读写（注册表 + config.txt）
│   ├── AiClient.cs                AI HTTP 调用、提示词、重试、token 统计、返回解析
│   ├── InvoiceParser.cs           发票字段识别（特征评分 + 本地正则）
│   ├── Rx.cs                      正则统一封装：单次匹配 200ms 超时，超时降级为「未匹配」
│   ├── ComplianceChecker.cs       费用合规检查（住宿晚数 / 标准）
│   ├── FontManager.cs             PDF 字体加载
│   ├── ReportBuilder.cs           汇总 PDF 排版（封面 / 明细表 / 影像附页 / 页脚）
│   └── InvoiceBatchProcessor.cs   批处理流程、并发、副本预去重、进度回调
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
│   ├── MainViewModel.cs          主窗口 ViewModel（829 行，最大的单文件）
│   └── AiSetupViewModel.cs       AI 配置向导 ViewModel
│
├── Views/                       窗口，x:Class 均为 InvoiceTool.Views.*
│   ├── MainWindow.xaml(.cs)      主窗口（拖放、选目录、报销人、日志、进度）
│   └── AiSetupWindow.xaml(.cs)   AI 配置向导
│
├── build.bat / build.ps1        目录发布脚本（带 zip 打包）
├── Publish.bat                  单文件发布脚本 → 仓库内 single\<时间戳>\
└── check-label.bat              检查文件/目录的完整性标签（拖放使用）
```

## 怎么编译

```bat
dotnet build InvoiceTool.csproj -c Release
```

## 怎么发布

两种发布方式都**实测可用**，按需要挑一种。两者产物目录都已在 `.gitignore` 里排除。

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

把整个程序打成**一个 `InvoiceTool.exe`**，输出到仓库目录下：

```
single\<时间戳>\InvoiceTool.exe
```

- 时间戳形如 `20261207-102812`，每次发布新建一个目录，**不会覆盖**上一次的产物
- 目录里只有 `InvoiceTool.exe`（约 170 MB），已关闭 pdb 生成，拷走 exe 这一个文件就能跑
- 输出路径用 `%~dp0` 拼，**不写死盘符**，仓库换到别的盘也能用
- 实际参数：

  ```bat
  dotnet publish -c Release -r win-x64 --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeAllContentForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=false ^
    -p:DebugType=None -p:DebugSymbols=false ^
    -o single\<时间戳>
  ```

- `EnableCompressionInSingleFile=false`：不压缩，代价是体积大，换来启动时不额外解压
- `IncludeAllContentForSelfExtract=true`：所有内容打进 exe，首运行时解压到 `%TEMP%\.net`（单文件自包含的正常机制）
- `--self-contained true`：目标机器不需要装 .NET
- 脚本会在结束时检查 `InvoiceTool.exe` 是否真的生成，缺失就报错停下（避免拿到半成品）

> 单文件模式曾在部分机器上被安全软件拦截，**经实测可正常使用**；发布失败时优先怀疑 exe 仍被上一进程占用。

## 常见改动位置

| 想改什么 | 去哪找 |
| --- | --- |
| 汇总 PDF 封面排版（标题、信息区、报销人/购买方/合计） | `Core/ReportBuilder.cs` → `DrawCoverHeader` / `DrawMeta` |
| 明细表列宽、表头、金额格式 | `Core/ReportBuilder.cs` → `DrawInvoiceTable` |
| 页脚（生成时间、页码、Confidential） | `Core/ReportBuilder.cs` → `DrawFooters` |
| 影像附页（发票截图嵌入） | `Core/ReportBuilder.cs` → 影像附页小节 |
| 发票字段识别规则 / 正则 | `Core/InvoiceParser.cs`（正则调用统一走 `Core/Rx.cs`） |
| AI 提示词与返回解析 | `Core/AiClient.cs` → `BuildPrompt` |
| 重试策略、超时、思考模式开关 | `Core/AiClient.cs` → `CallApi`（`MaxAttempts`、`RequestTimeout`） |
| 支持的服务商与计费单价 | `Core/AiProviders.cs` |
| AI 配置存到哪里（注册表 / config.txt） | `Core/AiConfigStore.cs` |
| 费用合规检查规则（住宿标准、晚数推断） | `Core/ComplianceChecker.cs` |
| 批处理流程、并发上限、副本预去重 | `Core/InvoiceBatchProcessor.cs`（`AiMaxConcurrency`、`CopySuffixPattern`） |
| 界面布局 | `Views/MainWindow.xaml` / `Views/AiSetupWindow.xaml` |
| 按钮行为、日志文案、保存兜底逻辑 | `ViewModels/MainViewModel.cs` |
| 主界面「报销人」输入框 | `Views/MainWindow.xaml`（第 1 张卡片第 2 行）+ `MainViewModel` 的 `Reimburser` 属性 |
| 日志 / 主题 / 窗口设置 | `Infrastructure/AppLog.cs`、`ThemeManager.cs`、`UiSettings.cs` |
| 崩溃弹窗、诊断报告 | `App.xaml.cs`、`Infrastructure/Diagnostics.cs` |

## 版本

`InvoiceTool.csproj` 里的 `<Version>` 是唯一版本号来源。
`build.ps1` 会读它来命名 zip，`Infrastructure/AppInfo.cs` 读它显示在标题栏和日志抬头。
