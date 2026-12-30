#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]] $Path,
    [ValidateRange(1, 1000)][int] $Top = 10
)

$ErrorActionPreference = 'Stop'

# 並行したジョブや試験の重複区間は一度だけ数え、ジョブ間の空白を含む経過時間と区別します。
function Measure-Intervals($Intervals) {
    $sorted = @($Intervals | Sort-Object Start)
    if ($sorted.Count -eq 0) { return }
    $end = $sorted[0].Start
    $active = [TimeSpan]::Zero
    foreach ($interval in $sorted) {
        if ($interval.End -lt $interval.Start) { throw "Invalid interval: $($interval.Name)" }
        if ($interval.Start -gt $end) { $end = $interval.Start }
        if ($interval.End -gt $end) {
            $active += $interval.End - $end
            $end = $interval.End
        }
    }
    [pscustomobject]@{
        ElapsedSeconds = ($end - $sorted[0].Start).TotalSeconds
        ActiveSeconds = $active.TotalSeconds
    }
}

function Read-JobTimes([string] $Root) {
    $file = Join-Path $Root 'jobs.json'
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { return }
    $data = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    foreach ($job in $data.jobs) {
        if ($job.conclusion -eq 'skipped') { continue }
        if (!$job.started_at -or !$job.completed_at) { throw "Incomplete job: $($job.name)" }
        [pscustomobject]@{
            Name = $job.name
            Start = [DateTimeOffset]$job.started_at
            End = [DateTimeOffset]$job.completed_at
            Seconds = ([DateTimeOffset]$job.completed_at - [DateTimeOffset]$job.started_at).TotalSeconds
            Result = $job.conclusion
        }
    }
}

function Read-ReceiptTimes([string] $Root) {
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -Force -File -Filter 'receipt-inventory.json') {
        $data = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        [pscustomobject]@{
            Count = $data.count
            GenerationMs = $data.generationMilliseconds
            PersistenceMs = $data.persistenceMilliseconds
            InventoryMs = ($data.measurements | Measure-Object elapsedMilliseconds -Sum).Sum
            VerificationMs = $data.verificationMilliseconds
            CleanupMs = $data.cleanupMilliseconds
            SeedAllocatedBytes = $data.seedAllocatedBytes
            DatabaseBytes = $data.databaseBytes
        }
    }
}

foreach ($directory in $Path) {
    $root = (Get-Item -LiteralPath $directory).FullName
    $cases = [Collections.Generic.List[object]]::new()
    $handoffs = [Collections.Generic.List[object]]::new()
    $suites = @(foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -Force -File -Filter '*.trx') {
        [xml]$report = Get-Content -LiteralPath $file.FullName -Raw
        $run = $report.TestRun
        if (!$run.Times.start -or !$run.Times.finish) { throw "Missing TRX times: $($file.Name)" }
        $suite = switch ($file.Directory.Name) {
            'InstallTestResults' { 'install_tests' }
            'NativeCaptureTestResults' { 'native_capture_tests' }
            default { $file.Directory.Name }
        }
        $first = $cases.Count
        $skipped = 0
        foreach ($test in $run.Results.UnitTestResult) {
            if (!$test) { continue }
            if ($test.outcome -eq 'NotExecuted') { $skipped++ }
            $cases.Add([pscustomobject]@{
                Suite = $suite
                Test = $test.testName
                Result = $test.outcome
                Seconds = if ($test.duration) { [TimeSpan]::Parse($test.duration, [cultureinfo]::InvariantCulture).TotalSeconds }
                SkipReason = if ($test.outcome -eq 'NotExecuted') { $test.Output.ErrorInfo.Message }
            })
            if ($test.Output.StdOut -match '(?m)^\d+ ms (\{[^\r\n]*"operationsAndSetupMs":[^\r\n]*\})\s*$') {
                $phases = $Matches[1] | ConvertFrom-Json
                $handoffs.Add([pscustomobject]@{
                    Test = $test.testName
                    LaunchMs = $phases.launchMs
                    IdentityMs = $phases.identityMs
                    ConvergenceMs = $phases.convergenceMs
                    OperationsAndSetupMs = $phases.operationsAndSetupMs
                    ShutdownMs = $phases.shutdownMs
                })
            }
        }
        $counts = $run.ResultSummary.Counters
        [pscustomobject]@{
            Name = $suite
            Start = [DateTimeOffset]$run.Times.start
            End = [DateTimeOffset]$run.Times.finish
            Seconds = ([DateTimeOffset]$run.Times.finish - [DateTimeOffset]$run.Times.start).TotalSeconds
            Total = $cases.Count - $first
            Passed = [int]$counts.passed
            Failed = [int]$counts.failed
            Skipped = $skipped
            Result = $run.ResultSummary.outcome
        }
    })
    if (!$suites.Count) { throw "No TRX reports in $root" }
    $jobs = @(Read-JobTimes $root)
    [pscustomobject]@{
        Run = Split-Path $root -Leaf
        JobTime = Measure-Intervals $jobs
        TestTime = Measure-Intervals $suites
        Jobs = $jobs
        Suites = $suites
        Slowest = @($cases | Where-Object Result -ne 'NotExecuted' | Sort-Object Seconds -Descending -Top $Top)
        Cases = $cases.ToArray()
        Handoffs = $handoffs.ToArray()
        Receipts = @(Read-ReceiptTimes $root)
    }
}
