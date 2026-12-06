# ============================================================
#  InvoiceTool 发布脚本
#  用法：
#    build.bat          完整发布（自包含 win-x64，解压双击即可运行，无需装 .NET）
#    build.bat fast     快速发布（依赖目标机器的 .NET 8 Desktop Runtime，体积小很多）
#  产物：
#    publish\                           发布目录
#    InvoiceTool-v<版本>-win-x64.zip    打包好的分发文件
# ============================================================
param(
    [Parameter(Position = 0)]
    [string]$Mode = ""
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# 让控制台正确显示中文
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj    = Join-Path $root 'InvoiceTool.csproj'
$outDir  = Join-Path $root 'publish'
$selfContained = -not ($Mode -ieq 'fast')

Set-Location $root

Write-Host ''
Write-Host '============================================'
Write-Host "  InvoiceTool 发布  (自包含：$(if ($selfContained) { '是' } else { '否' }))"
Write-Host '============================================'

# ---- 1. 检查 dotnet SDK ----
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    Write-Host '[错误] 没找到 dotnet，请先安装 .NET 8 SDK：' -ForegroundColor Red
    Write-Host '       https://dotnet.microsoft.com/download/dotnet/8.0' -ForegroundColor Red
    exit 1
}

# ---- 2. 从 csproj 读版本号 ----
[xml]$csproj = Get-Content $proj -Raw
$version = $csproj.Project.PropertyGroup.Version
if (-not $version) { $version = '0.0.0' }
Write-Host "[1/4] 版本号：v$version"

# ---- 3. 清理旧的发布目录 ----
if (Test-Path $outDir) {
    Write-Host "[2/4] 清理旧目录 publish ..."
    Remove-Item $outDir -Recurse -Force
} else {
    Write-Host '[2/4] 发布目录不存在，跳过清理'
}

# ---- 4. 发布 ----
# 注意：不要开 PublishSingleFile —— 单文件模式会在 %TEMP%\.net 解压原生库，部分机器上会被安全软件拦（见 README）
Write-Host '[3/4] dotnet publish -c Release -r win-x64 ...'
& dotnet publish $proj `
    -c Release -r win-x64 `
    --self-contained:$($selfContained.ToString().ToLowerInvariant()) `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -o $outDir --nologo

if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host '[错误] 发布失败，请把上面的报错信息发回来。' -ForegroundColor Red
    exit 1
}

$exe = Join-Path $outDir 'InvoiceTool.exe'
if (-not (Test-Path $exe)) {
    Write-Host ''
    Write-Host '[错误] 发布目录里没有 InvoiceTool.exe，产物不完整。' -ForegroundColor Red
    exit 1
}

# ---- 5. 打包 zip ----
$zip = Join-Path $root "InvoiceTool-v$version-win-x64.zip"
Write-Host "[4/4] 打包 $(Split-Path -Leaf $zip) ..."
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zip

if (-not (Test-Path $zip)) {
    Write-Host '[警告] zip 打包失败，但 publish 目录已经可以正常使用。' -ForegroundColor Yellow
    exit 0
}

$zipMB = [math]::Round((Get-Item $zip).Length / 1MB, 1)

Write-Host ''
Write-Host '============================================'
Write-Host '  发布完成' -ForegroundColor Green
Write-Host "  目录：  $outDir"
Write-Host "  压缩包：$zip  (约 $zipMB MB)"
Write-Host ''
if ($selfContained) {
    Write-Host '  该包自包含运行环境，解压后双击 InvoiceTool.exe 即可运行。'
} else {
    Write-Host '  快速包需要目标机器装有 .NET 8 Desktop Runtime；'
    Write-Host '  若要分发给别人，请用完整模式重新发布：build.bat'
}
Write-Host '============================================'
exit 0
