#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/PerformanceSelection.ps1"
. "$PSScriptRoot/RetentionWatch.ps1"

function Assert-Rejected([scriptblock]$Check, [string]$Reason) {
    try { & $Check } catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason"
}

# OR を含む絞り込み条件を保ったまま、引数だけが異なるケースも一回ずつ実行します。
$long = 'ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence.ExactRetirementCycleTests.ThreeYearsKeepRetainedBodiesAndContiguousProofBoundedAsync'
$short = 'Suite.Sample(count: 1)', 'Suite.Sample(count: 2)'
$filter = 'Category=Performance&(FullyQualifiedName~Sample|FullyQualifiedName~ExactRetirementCycleTests)'
$all = @($long) + $short
$groups = @(Get-PerformanceGroups $all $filter)
if ($groups.Count -ne 2 -or $groups[0].Filter -ne "($filter)&FullyQualifiedName=$long" -or
    $groups[1].Filter -ne "($filter)&FullyQualifiedName!=$long" -or
    $groups.Tests.Count -ne 3 -or (Compare-Object $all $groups.Tests)) { throw 'Invalid split' }
if (@(Get-PerformanceGroups @() $filter).Count -ne 0 -or
    (Get-PerformanceGroups $short $filter).Name -ne 'performance' -or
    (Get-PerformanceGroups @($long) $filter).Name -ne 'retention') { throw 'Invalid filtered selection' }
Assert-Rejected { Get-PerformanceGroups @($long, $long) $filter } 'Duplicate test'

$id = [guid]::NewGuid()
[xml]$report = @"
<TestRun>
  <TestDefinitions><UnitTest id="$id" name="$long"/></TestDefinitions>
  <Results><UnitTestResult testId="$id" testName="$long" outcome="Passed"/></Results>
  <ResultSummary outcome="Completed"><Counters total="1" failed="0"/></ResultSummary>
</TestRun>
"@
$seen = [Collections.Generic.HashSet[guid]]::new()
Assert-PerformanceResults @($long) $report $seen 0
Assert-Rejected { Assert-PerformanceResults @($long) $report $seen 0 } 'Duplicate'
Assert-Rejected { Assert-PerformanceResults @($long) $report @() 1 } 'exit=1'
Assert-Rejected { Assert-PerformanceResults $all $report @() 0 } 'Unreported'
$report.TestRun.Results.UnitTestResult.outcome = 'Failed'
Assert-Rejected { Assert-PerformanceResults @($long) $report @() 0 } 'Unsuccessful'
$report.TestRun.Results.UnitTestResult.outcome = 'NotExecuted'
Assert-Rejected { Assert-PerformanceResults @($long) $report @() 0 } 'Unsuccessful'
$report.TestRun.Results.UnitTestResult.outcome = 'Passed'
$report.TestRun.ResultSummary.outcome = 'Aborted'
Assert-Rejected { Assert-PerformanceResults @($long) $report @() 0 } 'Aborted'
$report.TestRun.Results.UnitTestResult.testId = [guid]::NewGuid().ToString()
Assert-Rejected { Assert-PerformanceResults @($long) $report @() 0 } 'Unexpected test'

$path = [IO.Path]::GetTempFileName()
try {
    [IO.File]::WriteAllText($path, "123 30 1000`n123 60 2")
    $first = Read-RetentionProgress $path
    if ($first.Day -ne 30) { throw 'Partial entry counted as progress' }
    [IO.File]::AppendAllText($path, "000`n")
    $next = Read-RetentionProgress $path
    if ($next.Day -ne 60 -or $next.ElapsedMs -ne 2000) { throw 'Missing checkpoint' }
    $state = @{ Day = -1; AdvancedAt = [TimeSpan]::Zero }
    $idle = [TimeSpan]::FromMinutes(15)
    $total = [TimeSpan]::FromMinutes(40)
    if ((Update-RetentionWatch $state $first ([TimeSpan]::FromMinutes(1)) $idle $total) -or
        (Update-RetentionWatch $state $first ([TimeSpan]::FromMinutes(16)) $idle $total) -ne 'no progress' -or
        (Update-RetentionWatch $state $next ([TimeSpan]::FromMinutes(16)) $idle $total) -or
        (Update-RetentionWatch $state $first ([TimeSpan]::FromMinutes(31)) $idle $total) -ne 'no progress' -or
        (Update-RetentionWatch $state @{ Day = 1095; ElapsedMs = 2400000 } $total $idle $total) -ne 'total limit') {
        throw 'Idle and total limits must be independent'
    }
} finally {
    [IO.File]::Delete($path)
}
