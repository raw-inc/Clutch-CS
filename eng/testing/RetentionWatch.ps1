#Requires -Version 7.0

# VSTest の無活動タイマーは試験中のログ出力では更新されないため、テストホストから完了日を受け取ります。
# 出力の更新時刻ではなく、末尾まで書き終わった行の日数で進行を判定します。
function Read-RetentionProgress([string]$Path) {
    if (![IO.File]::Exists($Path)) { return }
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $reader = [IO.StreamReader]::new($stream)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
    $rows = [regex]::Matches($text, '(?m)^(\d+) (\d+) (\d+)\n')
    if ($rows.Count) {
        $row = $rows[-1].Groups
        return [pscustomobject]@{ ProcessId = [int]$row[1].Value; Day = [int]$row[2].Value; ElapsedMs = [long]$row[3].Value }
    }
}

# VSTest の Blame と同じ SDK に含まれる診断クライアントを使い、テストホストだけのミニダンプを採取します。
function Save-RetentionDump([Diagnostics.Process]$TestHost, [string]$Path) {
    if (!$TestHost -or $TestHost.HasExited) { return }
    $version = dotnet --version
    $sdks = dotnet --list-sdks
    $sdk = $sdks | Where-Object { $_.StartsWith("$version [") } | Select-Object -Last 1
    if (!$sdk) { throw "SDK not found: $version" }
    $root = $sdk.Substring($sdk.IndexOf('[') + 1).TrimEnd(']')
    [void][Reflection.Assembly]::LoadFrom((Join-Path $root "$version/Extensions/Microsoft.Diagnostics.NETCore.Client.dll"))
    $client = [Microsoft.Diagnostics.NETCore.Client.DiagnosticsClient]::new($TestHost.Id)
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(1))
    try {
        $dump = $client.WriteDumpAsync([Microsoft.Diagnostics.NETCore.Client.DumpType]::Normal, $Path, $false, $deadline.Token)
        [void]$dump.GetAwaiter().GetResult()
    } finally { $deadline.Dispose() }
}

# 同じ到達点の再読や、経過時間だけの変化で無進捗の期限を繰り延べないようにします。
function Update-RetentionWatch($State, $Record, [TimeSpan]$Elapsed, [TimeSpan]$IdleLimit, [TimeSpan]$TotalLimit) {
    if ($Record -and $Record.Day -gt $State.Day) {
        $State.Day = $Record.Day
        $State.AdvancedAt = $Elapsed
        Write-Host "Retention: day=$($Record.Day)/1095 elapsed=$($Record.ElapsedMs)ms"
    }
    if ($Elapsed -ge $TotalLimit) { return 'total limit' }
    if ($Elapsed - $State.AdvancedAt -ge $IdleLimit) { return 'no progress' }
}

function Wait-RetentionRun {
    param(
        [Diagnostics.Process]$Runner, [string]$Progress,
        [TimeSpan]$IdleLimit, [TimeSpan]$TotalLimit
    )
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $state = @{ Day = -1; AdvancedAt = [TimeSpan]::Zero }
    $testHost = $null
    try {
        while (!$Runner.WaitForExit(1000)) {
            $record = Read-RetentionProgress $Progress
            if ($record) {
                if (!$testHost) {
                    $testHost = [Diagnostics.Process]::GetProcessById($record.ProcessId)
                }
                if ($record.ProcessId -ne $testHost.Id -or $record.Day -gt 1095) { throw 'Invalid retention progress.' }
            }
            $expired = Update-RetentionWatch $state $record $clock.Elapsed $IdleLimit $TotalLimit
            if ($expired) {
                try { Save-RetentionDump $testHost "$Progress.dmp" } catch { Write-Warning "Dump failed: $_" }
                throw "Retention incomplete ($expired): day=$($state.Day)/1095 elapsed=$($clock.Elapsed) idle=$($clock.Elapsed - $state.AdvancedAt)"
            }
        }
        if ($Runner.ExitCode -eq 0 -and (Read-RetentionProgress $Progress).Day -ne 1095) {
            throw "Retention incomplete: missing day 1095 in $Progress"
        }
    } finally {
        if ($testHost) { $testHost.Dispose() }
    }
}
