<#
.SYNOPSIS
  从 RemoteFlow 日志中提取会话时间线，用于核对断网、睡眠唤醒、自动重新连接等场景。

.DESCRIPTION
  只读日志，不改任何文件。按时间列出会话的创建、连接、失败 / 中断、关闭，以及资源占用采样和警告 / 错误，
  并把会话编号换成连接名称。默认读取本机数据目录今天的日志。

.EXAMPLE
  pwsh scripts/session-timeline.ps1
  pwsh scripts/session-timeline.ps1 -Since '14:30' -Until '15:10'
  pwsh scripts/session-timeline.ps1 -LogFile 'D:\Temp\rf-demo\data\logs\remoteflow-20261201.log'
#>
param(
    [string]$LogFile,
    [string]$Since,
    [string]$Until
)

if (-not $LogFile) {
    $root = if ($env:REMOTEFLOW_DATA_DIR) { $env:REMOTEFLOW_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'RemoteFlow' }
    $LogFile = Join-Path $root ("logs\remoteflow-{0:yyyyMMdd}.log" -f (Get-Date))
}
if (-not (Test-Path $LogFile)) { throw "找不到日志文件：$LogFile" }

$day = (Get-Item $LogFile).LastWriteTime.Date
$from = if ($Since) { $day + [TimeSpan]::Parse($Since) } else { [DateTime]::MinValue }
$to = if ($Until) { $day + [TimeSpan]::Parse($Until) } else { [DateTime]::MaxValue }

$names = @{}
$rules = @(
    @{ Kind = '创建'; Pattern = '已创建会话 "?(?<id>[0-9a-f-]{36})"?：(?<name>.+?) \(' },
    @{ Kind = '已连接'; Pattern = '会话 "?(?<id>[0-9a-f-]{36})"? 已连接' },
    @{ Kind = '失败/中断'; Pattern = '会话 "?(?<id>[0-9a-f-]{36})"? 连接失败' },
    @{ Kind = '已关闭'; Pattern = '已关闭会话 "?(?<id>[0-9a-f-]{36})"?' },
    @{ Kind = '自动重连失败'; Pattern = '自动重新连接失败' },
    @{ Kind = '资源'; Pattern = '资源占用' },
    @{ Kind = '警告/错误'; Pattern = '\[(WRN|ERR|FTL)\]' }
)

$previous = $null
$rows = foreach ($line in Get-Content $LogFile -Encoding utf8) {
    if ($line -notmatch '^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})') { continue }
    $time = [DateTime]::ParseExact($Matches.ts, 'yyyy-MM-dd HH:mm:ss.fff', $null)
    if ($time -lt $from -or $time -gt $to) { continue }

    foreach ($rule in $rules) {
        if ($line -notmatch $rule.Pattern) { continue }
        $id = $Matches['id']
        if ($rule.Kind -eq '创建' -and $id) { $names[$id] = $Matches['name'] }
        $text = ($line -replace '^\S+ \S+ \S+ \[\w+\] \S+ ', '')
        if ($id -and $names.ContainsKey($id)) { $text = $text.Replace($id, $names[$id]) }
        [pscustomobject]@{
            时间 = $time.ToString('HH:mm:ss.fff')
            间隔秒 = if ($previous) { [Math]::Round(($time - $previous).TotalSeconds, 1) } else { '' }
            类型 = $rule.Kind
            内容 = if ($text.Length -gt 160) { $text.Substring(0, 160) + '…' } else { $text }
        }
        $previous = $time
        break
    }
}

if (-not $rows) { "所选时间段内没有会话相关记录：$LogFile"; return }
$rows | Format-Table -AutoSize -Wrap
