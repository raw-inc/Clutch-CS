#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../eng/native-skia/NativeSkia.ps1')
$python = Resolve-SkiaPython
$original = $env:PATH
$tools = [IO.Directory]::CreateTempSubdirectory('skia-python-').FullName
function Assert-MissingPython([string] $Path) {
    try { $null = Resolve-SkiaPython $Path }
    catch {
        if ($_.Exception.Message -like 'Python 3.9 or newer*') { return }
        throw
    }
    throw "Unexpected fallback for '$Path'."
}
try {
    Assert-MissingPython (Join-Path $tools 'missing')
    $env:PATH = $tools
    Assert-MissingPython
    if ((Resolve-SkiaPython $python) -ne $python) { throw 'Explicit path was ignored.' }
    if (-not $IsWindows) {
        foreach ($name in @('python', 'python3')) {
            $path = Join-Path $tools $name
            $null = New-Item -ItemType SymbolicLink -Path $path -Target $python
            if ((Resolve-SkiaPython) -ne $path) { throw "Expected $name." }
        }
        Remove-Item -LiteralPath (Join-Path $tools 'python')
        if ((Resolve-SkiaPython) -ne $path) { throw 'python3 alone must suffice.' }
        Assert-MissingPython '/bin/false'
    }
} finally {
    $env:PATH = $original
    Remove-Item -LiteralPath $tools -Recurse
}
Write-Output 'PASS: Skia Python discovery and explicit path.'
