#Requires -Version 5.1
<#
.SYNOPSIS
  E2E 全量稳定运行器：锁定 Chromium、全量执行、失败自动重试一次、失败自动保留 trace/截图、
  区分真实失败与环境失败，并输出 e2e-summary.json。CI 与本地均使用此入口。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$AppDll = '',
    [string]$ArtifactsDir = '',
    [switch]$NoRetry,
    [string]$Filter = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot 'artifacts\e2e' }
$ArtifactsDir = [IO.Path]::GetFullPath($ArtifactsDir)
$resultsDir = Join-Path $ArtifactsDir 'results'
New-Item -ItemType Directory -Path $resultsDir -Force | Out-Null

$golden = $env:DATATRACE_E2E_GOLDEN
if ([string]::IsNullOrWhiteSpace($golden)) { $golden = 'compare'; $env:DATATRACE_E2E_GOLDEN = 'compare' }
if ($golden -eq 'off' -or $golden -eq 'capture-only') {
    throw 'E2E 禁止长期使用 capture-only（DATATRACE_E2E_GOLDEN=off）代替视觉比对；请使用 compare 或独立审核后 update。'
}
if (-not $AppDll) { $AppDll = Join-Path $repoRoot "src\DataTrace.Web\bin\$Configuration\net10.0\DataTrace.Web.dll" }
if (-not (Test-Path -LiteralPath $AppDll)) { throw "找不到应用产物：$AppDll" }
$env:DATATRACE_APP_DLL = $AppDll
$env:DATATRACE_E2E_BROWSER = if ($env:DATATRACE_E2E_BROWSER) { $env:DATATRACE_E2E_BROWSER } else { 'chromium' }
$env:DATATRACE_E2E_ARTIFACTS_DIR = $ArtifactsDir

& (Join-Path $PSScriptRoot 'install-browsers.ps1') -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

function Invoke-E2E([string]$runFilter, [string]$trxName) {
    $args = @(
        'test', (Join-Path $PSScriptRoot 'DataTrace.E2E.Tests.csproj'),
        '-c', $Configuration, '--no-build', '--nologo',
        '--logger', "trx;LogFileName=$trxName.trx",
        '--results-directory', $resultsDir
    )
    if ($runFilter) { $args += @('--filter', $runFilter) }
    & dotnet @args | Out-Host
    return $LASTEXITCODE
}

function Get-TrxFailures([string]$trxPath) {
    if (-not (Test-Path -LiteralPath $trxPath)) { return @() }
    $doc = New-Object System.Xml.XmlDocument
    $doc.Load($trxPath)
    $failures = @()
    foreach ($node in $doc.SelectNodes("//*[local-name()='UnitTestResult']")) {
        $outcome = [string]$node.Attributes['outcome'].Value
        if ($outcome -in @('Failed', 'Timeout', 'Aborted')) {
            $messages = @()
            foreach ($m in $node.SelectNodes(".//*[local-name()='Message']")) {
                if ($m.InnerText) { $messages += $m.InnerText.Trim() }
            }
            $failures += [pscustomobject]@{
                testName = [string]$node.Attributes['testName'].Value
                outcome = $outcome
                message = ($messages -join "`n")
            }
        }
    }
    return $failures
}

function Classify([string]$message) {
    $envPatterns = @(
        "Executable doesn't exist", 'Failed to launch', 'browserType.launch', 'net::ERR_CONNECTION_REFUSED',
        'net::ERR_CONNECTION_RESET', 'DataTrace.Web 启动失败', 'DataTrace.Web 在 60 秒内没有就绪',
        'DataTrace.Web output', 'ECONNREFUSED', 'EPERM', 'ENOSPC', 'Browser has been closed',
        'Target closed', 'Timed out waiting for browser', 'Download failed', 'Network timeout', 'Chromium 版本不匹配'
    )
    foreach ($p in $envPatterns) {
        if ($message -and $message.IndexOf($p, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            return [pscustomobject]@{ kind = 'environment'; reason = $p }
        }
    }
    return [pscustomobject]@{ kind = 'real'; reason = '断言或页面行为失败' }
}

function To-MethodFilter($failures) {
    $names = @()
    foreach ($f in $failures) {
        $name = [string]$f.testName
        $paren = $name.IndexOf('(')
        if ($paren -gt 0) { $name = $name.Substring(0, $paren) }
        if ($name) { $names += "FullyQualifiedName~$name" }
    }
    return (($names | Select-Object -Unique) -join '|')
}

$firstTrx = Join-Path $resultsDir 'e2e.trx'
$exitCode = Invoke-E2E $Filter 'e2e'
$firstFailures = @(Get-TrxFailures $firstTrx)
$finalFailures = @()
$retryAttempted = $false
$retryExitCode = 0

if ($firstFailures.Count -eq 0 -and $exitCode -ne 0) {
    $firstFailures = @([pscustomobject]@{
        testName = '(dotnet test)'
        outcome = 'Failed'
        message = "dotnet test 退出码 $exitCode 且未生成失败用例 TRX，请检查构建/浏览器环境。"
    })
    $finalFailures = $firstFailures
} elseif ($firstFailures.Count -gt 0 -and -not $NoRetry) {
    $retryAttempted = $true
    $retryFilter = To-MethodFilter $firstFailures
    Write-Host "首次运行失败 $($firstFailures.Count) 项，自动重试一次：$retryFilter" -ForegroundColor Yellow
    $retryExitCode = Invoke-E2E $retryFilter 'e2e-retry'
    $finalFailures = @(Get-TrxFailures (Join-Path $resultsDir 'e2e-retry.trx'))
    # 重试后仍失败，或首次失败但重试未覆盖到（例如过滤失败）均视为最终失败。
    if ($finalFailures.Count -eq 0 -and $retryExitCode -ne 0) { $finalFailures = $firstFailures }
} else {
    $finalFailures = $firstFailures
}

$classifiedFirst = @($firstFailures | ForEach-Object {
    $c = Classify $_.message
    [pscustomobject]@{ testName = $_.testName; outcome = $_.outcome; kind = $c.kind; reason = $c.reason; message = $_.message }
})
$classifiedFinal = @($finalFailures | ForEach-Object {
    $c = Classify $_.message
    [pscustomobject]@{ testName = $_.testName; outcome = $_.outcome; kind = $c.kind; reason = $c.reason; message = $_.message }
})
$summary = [pscustomobject]@{
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    browser = $env:DATATRACE_E2E_BROWSER
    goldenMode = $golden
    filter = $Filter
    fullRun = [string]::IsNullOrWhiteSpace($Filter)
    firstRunExitCode = $exitCode
    retryAttempted = $retryAttempted
    retryExitCode = $retryExitCode
    firstFailureCount = $firstFailures.Count
    finalFailureCount = $finalFailures.Count
    recoveredByRetry = ($firstFailures.Count -gt 0 -and $finalFailures.Count -eq 0 -and $retryAttempted)
    firstFailures = $classifiedFirst
    finalFailures = $classifiedFinal
    realFailureCount = @($classifiedFinal | Where-Object { $_.kind -eq 'real' }).Count
    environmentFailureCount = @($classifiedFinal | Where-Object { $_.kind -eq 'environment' }).Count
    artifactsDirectory = $ArtifactsDir
}
$summaryPath = Join-Path $ArtifactsDir 'e2e-summary.json'
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $summaryPath -Encoding UTF8
Write-Host "E2E 汇总：$summaryPath（首次失败 $($firstFailures.Count)，最终失败 $($finalFailures.Count)，真实失败 $($summary.realFailureCount)，环境失败 $($summary.environmentFailureCount)）"
if ($finalFailures.Count -gt 0) { exit 1 }
exit 0
