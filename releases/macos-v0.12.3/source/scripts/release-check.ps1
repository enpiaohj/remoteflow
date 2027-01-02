<#
.SYNOPSIS
    本地发布门禁：构建 → 三组测试 → 发布 → 产物冒烟。任何一步失败即以非零码退出。
.DESCRIPTION
    GitHub Actions 已停用，发布前用本脚本代替。偶发失败的测试不靠重跑放行：失败就中止并排查。
    冒烟使用隔离数据目录（REMOTEFLOW_DATA_DIR），不碰真实数据，也不与正在运行的实例互斥。
    本脚本不提交、不打标签、不推送。
.EXAMPLE
    pwsh scripts/release-check.ps1 -OutputDirectory D:\temp\release-check
#>
param(
    [Parameter(Mandatory)] [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
Set-Location $repository

function Invoke-Step([string] $Name, [scriptblock] $Action) {
    Write-Host "== $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "失败：$Name（退出码 $LASTEXITCODE）" }
}

if (Test-Path $OutputDirectory) { throw "输出目录已存在，请换一个空目录：$OutputDirectory" }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null

Invoke-Step '构建（Release）' { dotnet build RemoteFlow.slnx -c Release --nologo -v q }
foreach ($project in 'RemoteFlow.Core.Tests', 'RemoteFlow.IntegrationTests', 'RemoteFlow.IntegrationTests.Windows') {
    Invoke-Step "测试 $project" { dotnet test "tests/$project" -c Release --nologo --no-build --blame-hang-timeout 5m }
}

$publish = Join-Path $OutputDirectory 'publish'
Invoke-Step '发布 win-x64 单文件' { dotnet publish src/RemoteFlow.App -c Release -r win-x64 --nologo -v q -o $publish }

Write-Host '== 产物冒烟' -ForegroundColor Cyan
$executable = Join-Path $publish 'RemoteFlow.exe'
$data = Join-Path $OutputDirectory 'smoke-data'
$previous = $env:REMOTEFLOW_DATA_DIR
$env:REMOTEFLOW_DATA_DIR = $data
try {
    $process = Start-Process $executable -PassThru
    $deadline = (Get-Date).AddSeconds(60)
    while ($process.MainWindowHandle -eq 0 -and -not $process.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        $process.Refresh()
    }
    if ($process.HasExited -or $process.MainWindowHandle -eq 0) { throw '主窗口未出现' }
    Start-Sleep -Seconds 5
    [void] $process.CloseMainWindow()
    if (-not $process.WaitForExit(20000)) { $process.Kill(); throw '20 秒内未能退出' }
    if ($process.ExitCode -ne 0) { throw "退出码 $($process.ExitCode)" }
}
finally {
    $env:REMOTEFLOW_DATA_DIR = $previous
}

$leftover = @(Get-ChildItem $data -Recurse -Include '*-wal', '*-shm' | Where-Object { $_.FullName -notmatch '\\WebView2\\' })
if ($leftover.Count) { throw "退出后残留 SQLite 日志文件：$($leftover.Name -join ', ')" }
$lines = Get-ChildItem (Join-Path $data 'logs') -Filter *.log | Get-Content
$problems = @($lines | Where-Object { $_ -match '\[(WRN|ERR|FTL)\]' })
if ($problems.Count) { $problems | Select-Object -First 5 | Write-Host; throw "冒烟日志里有 $($problems.Count) 条警告或错误" }
$lines | Where-Object { $_ -match '启动耗时' } | ForEach-Object { Write-Host $_.Substring($_.IndexOf('启动耗时')) }

$item = Get-Item $executable
Write-Host '== 更新压缩包自检' -ForegroundColor Cyan
$version = $item.VersionInfo.ProductVersion.Split('+')[0]
$packageName = "RemoteFlow-v$version-win-x64"
$packageExe = Join-Path $OutputDirectory "$packageName.exe"
$packageZip = Join-Path $OutputDirectory "$packageName.zip"
Copy-Item $executable $packageExe
Compress-Archive -Path $packageExe -DestinationPath $packageZip
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($packageZip)
try {
    $names = @($archive.Entries | ForEach-Object { $_.FullName })
    if ($names.Count -ne 1 -or $names[0] -ne "$packageName.exe") {
        throw "更新压缩包内容不符：应只含 $packageName.exe，实际为 $($names -join ', ')"
    }
}
finally { $archive.Dispose() }
Write-Host "更新压缩包 $packageName.zip 只含 $packageName.exe。"
Write-Host ("通过。版本 {0}，EXE {1:N0} 字节，SHA-256 {2}" -f $item.VersionInfo.ProductVersion, $item.Length, (Get-FileHash $executable).Hash) -ForegroundColor Green
exit 0
