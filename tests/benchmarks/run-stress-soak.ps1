#Requires -Version 7.0
<#
.SYNOPSIS
  运行压力和长时间稳定性测试（Category=Stress/Soak）及性能门禁（Category=Performance）。
#>
param(
    [ValidateSet('Stress', 'Soak', 'Performance', 'All')][string]$Category = 'All',
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$OutputDirectory = 'artifacts/stress-soak'
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$filter = switch ($Category) {
    'Stress' { 'Category=Stress' }
    'Soak' { 'Category=Soak' }
    'Performance' { 'Category=Performance' }
    default { 'Category=Stress|Category=Soak|Category=Performance' }
}
New-Item -ItemType Directory -Path (Join-Path $repoRoot $OutputDirectory) -Force | Out-Null
& dotnet test (Join-Path $repoRoot 'tests/DataTrace.Tests/DataTrace.Tests.csproj') `
    -c $Configuration --nologo --filter $filter `
    --logger "trx;LogFileName=stress-soak.trx" `
    --results-directory (Join-Path $repoRoot $OutputDirectory)
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "压力/长稳/性能门禁通过：$filter"
exit 0
