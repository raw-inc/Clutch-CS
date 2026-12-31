#Requires -Version 7.0

function Get-PerformanceGroups([string[]]$Names, [string]$Filter) {
    $retention = 'ReArtWord.Contents.BackgroundService.Unit.Tests.Persistence.ExactRetirementCycleTests.ThreeYearsKeepRetainedBodiesAndContiguousProofBoundedAsync'
    $unique = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($name in $Names) {
        if (!$unique.Add($name)) { throw "Duplicate test in discovery: $name" }
    }
    if ($unique.Remove($retention)) {
        [pscustomobject]@{ Name = 'retention'; Filter = "($Filter)&FullyQualifiedName=$retention"; Tests = @($retention) }
    }
    if ($unique.Count) {
        [pscustomobject]@{ Name = 'performance'; Filter = "($Filter)&FullyQualifiedName!=$retention"; Tests = @($unique) }
    }
}

function Assert-PerformanceResults {
    param([string[]]$Expected, [xml]$Report, [Collections.Generic.HashSet[guid]]$SeenIds, [int]$ExitCode)
    $run = $Report.TestRun
    $summary = $run.ResultSummary
    # 検出した引数付きの完全名を TRX の定義に対応付け、結果は testId で照合します。
    # Theory の行ごとの欠落と、二つの実行に同じテストが含まれる誤りを件数だけで相殺しません。
    $missing = [Collections.Generic.HashSet[string]]::new($Expected, [StringComparer]::Ordinal)
    $definitions = @{}
    foreach ($definition in $run.TestDefinitions.UnitTest) {
        if (!$definition) { continue }
        $definitions.Add([guid]$definition.id, $definition.name)
    }
    foreach ($result in $run.Results.UnitTestResult) {
        if (!$result) { continue }
        $id = [guid]$result.testId
        if ($id -eq [guid]::Empty -or !$SeenIds.Add($id)) { throw "Duplicate or empty test ID: $id" }
        $name = $definitions[$id]
        if (!$name -or $name -cne $result.testName -or !$missing.Remove($name)) {
            throw "Unexpected test: $id $($result.testName)"
        }
        if ($result.outcome -eq 'NotExecuted' -and $result.Output.ErrorInfo.Message) { continue }
        if ($result.outcome -ne 'Passed') { throw "Unsuccessful test: $name ($($result.outcome))" }
    }
    if ($missing.Count) { throw "Unreported tests: $($missing -join ', ')" }
    if ($ExitCode -ne 0 -or $summary.outcome -ne 'Completed' -or [int]$summary.Counters.failed -ne 0 -or
        [int]$summary.Counters.total -ne $Expected.Count -or $definitions.Count -ne $Expected.Count) {
        throw "Incomplete test run: exit=$ExitCode outcome=$($summary.outcome) expected=$($Expected.Count) reported=$($summary.Counters.total)"
    }
}
