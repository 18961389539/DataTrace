#Requires -Version 7.0
<#
.SYNOPSIS
  解析 Cobertura 覆盖率并追加趋势记录，可选与基线最小覆盖率比较。
#>
param(
    [string]$CoverageDirectory = 'artifacts/coverage',
    [string]$TrendFile = 'artifacts/quality/coverage-trend.json',
    [string]$BaselineFile = 'tests/benchmarks/coverage-baseline.json'
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (-not [IO.Path]::IsPathRooted($CoverageDirectory)) { $CoverageDirectory = Join-Path $repoRoot $CoverageDirectory }
if (-not [IO.Path]::IsPathRooted($TrendFile)) { $TrendFile = Join-Path $repoRoot $TrendFile }
if (-not [IO.Path]::IsPathRooted($BaselineFile)) { $BaselineFile = Join-Path $repoRoot $BaselineFile }

$files = @(Get-ChildItem -Path $CoverageDirectory -Recurse -Filter 'coverage.cobertura.xml' -ErrorAction SilentlyContinue)
if ($files.Count -eq 0) {
    throw "没有找到 Cobertura 覆盖率报告：$CoverageDirectory"
}
$lineRates = @()
$branchRates = @()
foreach ($file in $files) {
    [xml]$doc = Get-Content -Raw -LiteralPath $file.FullName
    $lineRates += [double]$doc.coverage.'line-rate'
    $branchRates += [double]$doc.coverage.'branch-rate'
}
$line = [Math]::Round(($lineRates | Measure-Object -Average).Average * 100, 2)
$branch = [Math]::Round(($branchRates | Measure-Object -Average).Average * 100, 2)

$trend = @()
if (Test-Path -LiteralPath $TrendFile) {
    try { $trend = @(Get-Content -Raw -LiteralPath $TrendFile | ConvertFrom-Json) } catch { $trend = @() }
}
$entry = [pscustomobject]@{
    timestampUtc = [DateTime]::UtcNow.ToString('o')
    commit = if ($env:GITHUB_SHA) { $env:GITHUB_SHA } else { '' }
    lineRatePercent = $line
    branchRatePercent = $branch
    reports = $files.Count
}
$trend += $entry
New-Item -ItemType Directory -Path (Split-Path -Parent $TrendFile) -Force | Out-Null
$trend | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $TrendFile -Encoding UTF8
Write-Host "覆盖率：line=$line% branch=$branch% (报告数 $($files.Count))，趋势已写入 $TrendFile"

if (Test-Path -LiteralPath $BaselineFile) {
    $baseline = Get-Content -Raw -LiteralPath $BaselineFile | ConvertFrom-Json
    $minimumLine = [double]$baseline.minimumLineRatePercent
    if ($line -lt $minimumLine) {
        Write-Host "覆盖率低于基线：$line% < $minimumLine%" -ForegroundColor Red
        exit 2
    }
    Write-Host "覆盖率满足基线：$line% >= $minimumLine%"
}
exit 0
