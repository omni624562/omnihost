# OmniHost 自動測試：一次建置、跑完全部檢查、列出結果。
#
#   pwsh tests\run.ps1                    全部（繁體中文與英文介面各跑一次）
#   pwsh tests\run.ps1 -Only unit,import  只跑指定的組別（unit、import、paste、status、about、titlebar）
#   pwsh tests\run.ps1 -Lang zh-TW        只跑一種語言
#   pwsh tests\run.ps1 -Published dist\OmniHost.exe   檢查 publish.ps1 產生的執行檔（平常由 publish.ps1 呼叫）
#
# 建置結果、測試用的設定、記錄與截圖都放在暫存資料夾的 OmniHostTests 底下，
# 不會動到專案的 bin\、平常使用的設定（%APPDATA%\OmniHost）與已存的密碼；OmniHost 開著也可以跑。
# 測試時會短暫出現幾個 OmniHost 視窗，不會搶走鍵盤焦點，跑完自己關閉。
param(
    [string[]]$Only = @('unit', 'import', 'paste', 'status', 'about', 'titlebar', 'ux', 'more', 'vnc', 'forward', 'ai', 'tools', 'multi', 'overview', 'sftp', 'relay', 'edit', 'panes', 'accounts', 'palette', 'look'),
    [string[]]$Lang = @('zh-TW', 'en'),
    [string]$Published,
    [string]$Root = (Join-Path ([IO.Path]::GetTempPath()) 'OmniHostTests')
)
$ErrorActionPreference = 'Stop'
if ($Published) {
    $Published = (Resolve-Path $Published).Path
    if (-not $PSBoundParameters.ContainsKey('Only')) { $Only = @('published'); $Lang = @($Lang[0]) }
}
$repo = Split-Path $PSScriptRoot -Parent
$build = Join-Path $Root 'build'
$run = Join-Path $Root ('run-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))

Write-Host '建置中…'
$log = dotnet build (Join-Path $PSScriptRoot 'OmniHost.Tests.csproj') -c Debug --artifacts-path $build -nologo -v q -tl:off 2>&1
if ($LASTEXITCODE -ne 0) { $log | Select-String ' error ' | ForEach-Object { "$_" } | Sort-Object -Unique | Select-Object -First 20 | Out-Host; Write-Host '建置失敗' -ForegroundColor Red; exit 1 }
$exe = Join-Path $build 'bin\OmniHost.Tests\debug\OmniHost.Tests.exe'

# 每一組、每種語言各用一個程式與一個全新的設定資料夾，同時執行；一次最多 8 個，太擠時靠計時判斷的檢查會誤判
$started = @()
$jobs = foreach ($group in $Only) {
    foreach ($l in $Lang) {
        $dir = Join-Path $run "$group-$l"
        New-Item -ItemType Directory -Force (Join-Path $dir 'out') | Out-Null
        while (@($started | Where-Object { -not $_.HasExited }).Count -ge 8) { Start-Sleep -Milliseconds 200 }
        $env:OMNIHOST_DATA = Join-Path $dir 'data'
        $job = [pscustomobject]@{
            Name = "$group（$l）"; Dir = $dir
            Process = Start-Process $exe -ArgumentList $group, "`"$dir\out`"", "`"$repo`"", $l, "`"$Published`"" -PassThru -NoNewWindow `
                -RedirectStandardOutput (Join-Path $dir 'stdout.txt') -RedirectStandardError (Join-Path $dir 'stderr.txt')
        }
        $started += $job.Process
        $job
    }
}
Remove-Item Env:OMNIHOST_DATA

$failed = 0
foreach ($job in $jobs) {
    if (-not $job.Process.WaitForExit(180000)) { $job.Process.Kill($true) } # 連同它啟動的程式一起結束
    $job.Process.WaitForExit()
    $lines = @(Get-Content (Join-Path $job.Dir 'stdout.txt') -Encoding utf8 -ErrorAction SilentlyContinue)
    $bad = @($lines | Where-Object { $_ -match '^\s*FAIL ' })
    $summary = $lines | Where-Object { $_ -match '^== 結果' } | Select-Object -Last 1
    if ($job.Process.ExitCode -eq 0 -and $bad.Count -eq 0 -and $summary) {
        Write-Host ("通過  {0}  {1}" -f $job.Name, ($summary -replace '^== 結果：', ''))
    }
    else {
        $failed++
        Write-Host ("失敗  {0}  （結束代碼 {1}）" -f $job.Name, $job.Process.ExitCode) -ForegroundColor Red
        $bad | ForEach-Object { Write-Host "      $_" -ForegroundColor Red }
        Get-Content (Join-Path $job.Dir 'stderr.txt') -Encoding utf8 -ErrorAction SilentlyContinue | Select-Object -First 5 | ForEach-Object { Write-Host "      $_" -ForegroundColor Red }
    }
}
# 只留最近 5 次的記錄與截圖
Get-ChildItem $Root -Directory | Where-Object Name -Match '^run-\d{8}-\d{6}$' | Sort-Object Name -Descending | Select-Object -Skip 5 |
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "記錄與截圖：$run"
if ($failed -gt 0) { Write-Host "有 $failed 組失敗" -ForegroundColor Red; exit 1 }
Write-Host '全部通過' -ForegroundColor Green
