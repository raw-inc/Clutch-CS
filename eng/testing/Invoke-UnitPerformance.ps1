#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Filter,
    [string]$ResultsDirectory = 'artifacts/TestResults/performance-Unit',
    [switch]$AllowEmpty
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/PerformanceSelection.ps1"
. "$PSScriptRoot/RetentionWatch.ps1"

$project = 'ReArtWord.Contents.BackgroundService.Unit.Tests'
$assembly = (Get-Item -LiteralPath "$PSScriptRoot/../../tests/$project/bin/Release/net11.0/$project.dll").FullName
$settings = Join-Path $PSScriptRoot 'ci.runsettings'
$selection = 'Category=Performance'
if (![string]::IsNullOrWhiteSpace($Filter)) { $selection += "&($Filter)" }

# 分割前の対象を一度だけ列挙します。FullyQualifiedName だけでは Theory の引数を区別できません。
$inventory = dotnet test $assembly --settings $settings --list-tests --filter $selection
if ($LASTEXITCODE -ne 0) { throw "Unit performance discovery failed: $inventory" }
$names = @($inventory | Where-Object { $_ -match '^\s+ReArtWord\.' } | ForEach-Object { $_.Trim() })
if (!$names.Count) {
    if ($AllowEmpty -and ![string]::IsNullOrWhiteSpace($Filter)) { return 0 }
    throw "No unit performance tests matched: $selection"
}
$groups = @(Get-PerformanceGroups $names $selection)
$results = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsDirectory)).FullName
$ids = [Collections.Generic.HashSet[guid]]::new()
$runId = [guid]::NewGuid().ToString('N')
$errors = @()
foreach ($group in $groups) {
    $name = $group.Name
    $file = "$name-$runId.trx"
    $config = $settings
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
    $start.UseShellExecute = $false
    if ($name -eq 'retention') {
        # 1,095 日の実測（最長約 18.3 分）に対し、約 2 倍を 5 分単位で切り上げて総時間を制限します。
        # 無進捗の上限は従来どおりです。ほかの試験や共通 runsettings は変更しません。
        [xml]$dedicated = Get-Content -LiteralPath $settings -Raw
        $blame = $dedicated.SelectSingleNode('//CollectDumpOnTestSessionHang')
        $idleLimit = [TimeSpan]::ParseExact($blame.TestTimeout, "m'm'", [cultureinfo]::InvariantCulture)
        $totalLimit = [TimeSpan]::FromMinutes(40)
        $blame.TestTimeout = "$($totalLimit.TotalMinutes)m"
        $config = Join-Path $results "retention-$runId.runsettings"
        $dedicated.Save($config)
        $progress = Join-Path $results "retention-$runId.progress"
        $start.Environment['CONTENTS_RETENTION_PROGRESS'] = $progress
    }
    foreach ($argument in @('test', $assembly, '--settings', $config, '--filter', $group.Filter,
        '--logger', "trx;LogFileName=$file", '--logger', 'console;verbosity=normal', '--results-directory', $results,
        '--', 'xUnit.ParallelizeTestCollections=false', 'RunConfiguration.TreatNoTestsAsError=true')) {
        $start.ArgumentList.Add($argument)
    }
    Write-Host "Unit performance: $name ($($group.Tests.Count) cases)"
    $runner = [Diagnostics.Process]::Start($start)
    try {
        if ($name -eq 'retention') { Wait-RetentionRun $runner $progress $idleLimit $totalLimit }
        else { $runner.WaitForExit() }
        $path = Join-Path $results $file
        if (![IO.File]::Exists($path)) { throw "Missing TRX: exit=$($runner.ExitCode) expected=$($group.Tests.Count)" }
        [xml]$report = Get-Content -LiteralPath $path -Raw
        Assert-PerformanceResults $group.Tests $report $ids $runner.ExitCode
    } catch {
        $errors += "$name incomplete: $_"
    } finally {
        if (!$runner.HasExited) { $runner.Kill($true); $runner.WaitForExit() }
        $runner.Dispose()
    }
}
if ($errors.Count) { throw ($errors -join [Environment]::NewLine) }
return $ids.Count
