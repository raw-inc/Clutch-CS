#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$measure = Join-Path $PSScriptRoot 'Measure-Validation.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ("clutch-validation-times-" + [guid]::NewGuid())
[void][IO.Directory]::CreateDirectory($root)
try {
    $before = [IO.Directory]::CreateDirectory((Join-Path $root 'before')).FullName
    $after = [IO.Directory]::CreateDirectory((Join-Path $root 'after')).FullName
    $unit = [IO.Directory]::CreateDirectory((Join-Path $before 'unit')).FullName
    @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times start="2026-01-01T00:00:00Z" finish="2026-01-01T00:00:10Z" />
  <Results>
    <UnitTestResult testName="case(value: 1)" duration="00:00:09" outcome="Passed">
      <Output><StdOut>0 ms {"members":"abc"}
1000 ms {"identityMs":100,"convergenceMs":500,"operationsAndSetupMs":350,"shutdownMs":40,"launchMs":10}</StdOut></Output>
    </UnitTestResult>
    <UnitTestResult testName="case(value: 2)" duration="00:00:08" outcome="Failed" />
    <UnitTestResult testName="interactive" outcome="NotExecuted">
      <Output><ErrorInfo><Message>Session 0</Message></ErrorInfo></Output>
    </UnitTestResult>
    <UnitTestResult testName="aborted" outcome="Aborted" />
  </Results>
  <ResultSummary outcome="Aborted"><Counters total="4" executed="2" failed="1" passed="1" /></ResultSummary>
</TestRun>
'@ | Set-Content -LiteralPath (Join-Path $unit 'report.trx')
    @'
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times start="2026-01-01T09:00:05+09:00" finish="2026-01-01T09:00:15+09:00" />
  <Results />
  <ResultSummary><Counters total="0" executed="0" failed="0" passed="0" /></ResultSummary>
</TestRun>
'@ | Set-Content -LiteralPath (Join-Path $before 'empty.trx')
    Copy-Item -LiteralPath (Join-Path $before 'empty.trx') -Destination $after
    @'
{"jobs":[
  {"name":"packaging","started_at":"2026-01-01T00:00:03Z","completed_at":"2026-01-01T00:00:10Z"},
  {"name":"regression","started_at":"2026-01-01T00:00:00Z","completed_at":"2026-01-01T00:00:15Z"},
  {"name":"unused","conclusion":"skipped"},
  {"name":"summary","started_at":"2026-01-01T00:00:20Z","completed_at":"2026-01-01T00:00:22Z"}
]}
'@ | Set-Content -LiteralPath (Join-Path $before 'jobs.json')
    '{"count":4096,"measurements":[{"elapsedMilliseconds":1.25},{"elapsedMilliseconds":2}]}' |
        Set-Content -LiteralPath (Join-Path $before 'receipt-inventory.json')
    '{"count":4096,"measurements":[{"elapsedMilliseconds":3}],"generationMilliseconds":15,"persistenceMilliseconds":45,"seedAllocatedBytes":8192,"verificationMilliseconds":4,"cleanupMilliseconds":1}' |
        Set-Content -LiteralPath (Join-Path $after 'receipt-inventory.json')
    $a, $b = & $measure -Path $before,$after -Top 1
    if ($a.TestTime.ActiveSeconds -ne 15 -or $a.JobTime.ElapsedSeconds -ne 22 -or $a.JobTime.ActiveSeconds -ne 17) {
        throw 'Overlapping tests and builds were counted incorrectly.'
    }
    if ($a.Slowest.Count -ne 1 -or $a.Slowest[0].Test -ne 'case(value: 1)' -or $a.Handoffs[0].ConvergenceMs -ne 500) {
        throw 'Case arguments or handoff timings were lost.'
    }
    $suite = $a.Suites | Where-Object Name -eq 'unit'
    if ($suite.Failed -ne 1 -or $suite.Skipped -ne 1 -or $suite.Result -ne 'Aborted' -or $a.Cases[2].SkipReason -ne 'Session 0') {
        throw 'Unexpected test coverage.'
    }
    if ($null -ne $a.Receipts[0].GenerationMs -or $a.Receipts[0].InventoryMs -ne 3.25) {
        throw 'Missing legacy phase data must not be reported as zero.'
    }
    $receipt = $b.Receipts[0]
    if ($receipt.GenerationMs -ne 15 -or $receipt.PersistenceMs -ne 45 -or $receipt.InventoryMs -ne 3 -or
        $receipt.SeedAllocatedBytes -ne 8192 -or $receipt.VerificationMs -ne 4 -or $receipt.CleanupMs -ne 1) {
        throw 'Receipt preparation and inventory measurements must remain separate.'
    }
    if ($b.Cases.Count -ne 0 -or $b.TestTime.ActiveSeconds -ne 10 -or $null -ne $b.JobTime) {
        throw 'Separate runs or empty selections were combined.'
    }
    '{"jobs":[{"name":"backwards","started_at":"2026-01-01T00:00:03Z","completed_at":"2026-01-01T00:00:01Z"}]}' |
        Set-Content -LiteralPath (Join-Path $after 'jobs.json')
    try {
        $null = & $measure -Path $after
        throw 'Negative durations were accepted.'
    } catch {
        if ($_.Exception.Message -notlike '*Invalid interval: backwards*') { throw }
    }
    Write-Output 'Validation timing checks passed.'
} finally {
    [IO.Directory]::Delete($root, $true)
}
