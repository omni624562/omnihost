# 產生可以帶到別台電腦直接執行的 OmniHost.exe：單一檔案、內含 .NET，對方不必安裝任何東西。
#
#   pwsh publish.ps1            產生 dist\OmniHost.exe，再實際啟動它檢查一次（能開視窗、能開 SSH 終端機）
#   pwsh publish.ps1 -NoCheck   只產生，不檢查
#
# 版本號在 OmniHost.csproj 的 <Version>。
# .NET 內建的各國語言資源只留繁體中文（英文是內建的，不必另外留）；其他語言的 Windows 上，少數系統訊息會顯示英文。
# 對方的電腦需要：64 位元的 Windows 10／11，以及 WebView2 Runtime（Windows 11 內建）。
# 第一次執行會把內容解開到暫存資料夾（%TEMP%\.net\OmniHost），所以第一次啟動比較慢。
# 建置用的暫存檔放在暫存資料夾（做完就刪），不會動到專案的 bin\ 與 obj\；平常用的 OmniHost 開著也可以執行，
# 但開著的如果是 dist\OmniHost.exe 本身，要先關掉。
param([switch]$NoCheck)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) 'OmniHostPublish'
$dist = Join-Path $PSScriptRoot 'dist'

Write-Host '產生執行檔中…'
$log = dotnet publish (Join-Path $PSScriptRoot 'OmniHost.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:SatelliteResourceLanguages=zh-Hant `
    --artifacts-path $work -o $dist -nologo -v q -tl:off 2>&1
if ($LASTEXITCODE -ne 0) { $log | Select-String ' error ' | ForEach-Object { "$_" } | Sort-Object -Unique | Select-Object -First 20 | Out-Host; Write-Host '失敗' -ForegroundColor Red; exit 1 }

$exe = Get-Item (Join-Path $dist 'OmniHost.exe')
Write-Host ("完成：{0}（版本 {1}，{2:0} MB）" -f $exe.FullName, ($exe.VersionInfo.ProductVersion -replace '\+.*$', ''), ($exe.Length / 1MB))
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue # 建置用的暫存檔（約 190 MB）不留
if ($NoCheck) { exit 0 }

Write-Host '檢查執行檔（會短暫出現一個 OmniHost 視窗）…'
& (Join-Path $PSScriptRoot 'tests\run.ps1') -Published $exe.FullName
exit $LASTEXITCODE
