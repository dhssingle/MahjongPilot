param(
    [ValidateRange(2000, 2099)][int] $Year = 2026,
    [ValidateRange(1, 12)][int] $Month = 1,
    [ValidateRange(0, 31)][int] $Day = 0,
    [ValidateRange(0, 31)][int] $ThroughDay = 0,
    [ValidateRange(60, 36000)][int] $BudgetSeconds = 1800,
    [ValidateRange(0, 100)][int] $Restarts = 10,
    [switch] $Hints,
    [switch] $McAssist,
    [string] $Output,
    [switch] $ClockWorker,
    [int] $OwnerProcessId
)

$ErrorActionPreference = 'Stop'
$monthEnd = [DateTime]::DaysInMonth($Year, $Month)
if ($ThroughDay -gt $monthEnd) { throw "ThroughDay $ThroughDay is outside the requested month." }
$openThrough = if ($ThroughDay) { $ThroughDay } else { $monthEnd }
if ($Day -gt $openThrough) { throw "Day $Day is later than the last open date ($openThrough)." }
$target = [DateTime]::new($Year, $Month, $openThrough, 12, 0, 0, [DateTimeKind]::Local)

if ($ClockWorker) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The clock worker requires an administrator token.'
    }
    $begin = Join-Path $Output 'clock-begin.flag'
    $release = Join-Path $Output 'clock-release.flag'
    New-Item -ItemType File -Path (Join-Path $Output 'clock-ready.flag') | Out-Null
    $handshake = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $begin)) {
        if ((Test-Path -LiteralPath $release) -or $handshake.Elapsed.TotalSeconds -ge 60) { return }
        Start-Sleep -Milliseconds 200
    }
    if ((Test-Path -LiteralPath $release) -or -not (Get-Process -Id $OwnerProcessId -ErrorAction SilentlyContinue)) { return }

    $original = [DateTime]::Now
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $changed = $false
    try {
        Set-Date -Date $target | Out-Null
        $changed = $true
        Get-Date -Format o | Set-Content -LiteralPath (Join-Path $Output 'clock-active.txt')
        while ($clock.Elapsed.TotalSeconds -lt $BudgetSeconds -and -not (Test-Path -LiteralPath $release) -and (Get-Process -Id $OwnerProcessId -ErrorAction SilentlyContinue)) {
            Start-Sleep -Milliseconds 250
        }
    }
    catch {
        $_.Exception.Message | Set-Content -LiteralPath (Join-Path $Output 'clock-error.txt')
        throw
    }
    finally {
        if ($changed) {
            $expected = $original.Add($clock.Elapsed)
            Set-Date -Date $expected | Out-Null
            @{
                Expected = $expected.ToString('o')
                Actual = [DateTime]::Now.ToString('o')
            } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Output 'clock-restored.json')
        }
    }
    return
}

$repo = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $repo 'src/MahjongPilot/bin/Release/net10.0-windows10.0.22000.0/MahjongPilot.dll'
if (-not (Test-Path -LiteralPath $dll)) { throw 'Build MahjongPilot in Release before starting the batch.' }
if (-not $Output) {
    $Output = Join-Path ([IO.Path]::GetTempPath()) ('MahjongPilot/{0:yyyy-MM}/{1}' -f $target, [guid]::NewGuid())
}
$parentDirectory = Split-Path -Parent $Output
if ($parentDirectory) { New-Item -ItemType Directory -Path $parentDirectory -Force | Out-Null }
$attempt = (New-Item -ItemType Directory -Path $Output).FullName
$frames = @(Get-Process ApplicationFrameHost -ErrorAction SilentlyContinue | Where-Object MainWindowTitle -eq 'Microsoft Mahjong')
if ($frames.Count -gt 1) { throw 'Multiple Microsoft Mahjong windows are open.' }
$worker = $null
$game = $null
$status = 2
$clockLock = [Threading.Mutex]::new($false, 'Local\MahjongPilot.TestClock')
$ownsClock = $false
try {
    try { $ownsClock = $clockLock.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsClock = $true }
    if (-not $ownsClock) { throw 'Another MahjongPilot test already owns the system clock.' }
    $workerArguments = '-NoProfile -ExecutionPolicy RemoteSigned -File "{0}" -ClockWorker -Year {1} -Month {2} -ThroughDay {3} -BudgetSeconds {4} -Output "{5}" -OwnerProcessId {6}' -f $PSCommandPath, $Year, $Month, $openThrough, $BudgetSeconds, $attempt, $PID
    $worker = Start-Process -FilePath "$env:WINDIR/System32/WindowsPowerShell/v1.0/powershell.exe" -Verb RunAs -WindowStyle Hidden -PassThru -ArgumentList $workerArguments
    $handshake = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath (Join-Path $attempt 'clock-ready.flag'))) {
        if ($worker.HasExited -or $handshake.Elapsed.TotalSeconds -ge 35) { throw 'The clock worker did not confirm administrator access.' }
        Start-Sleep -Milliseconds 200
    }
    if ($frames.Count -eq 1) {
        if (-not $frames[0].CloseMainWindow()) { throw 'Could not close the verified Microsoft Mahjong window.' }
        $closeWait = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 200
            $frames[0].Refresh()
        } while (-not $frames[0].HasExited -and $frames[0].MainWindowTitle -eq 'Microsoft Mahjong' -and $closeWait.Elapsed.TotalSeconds -lt 10)
        if (-not $frames[0].HasExited -and $frames[0].MainWindowTitle -eq 'Microsoft Mahjong') {
            throw 'The previous Microsoft Mahjong window is still open.'
        }
    }
    New-Item -ItemType File -Path (Join-Path $attempt 'clock-begin.flag') | Out-Null
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath (Join-Path $attempt 'clock-active.txt'))) {
        $clockError = Join-Path $attempt 'clock-error.txt'
        if (Test-Path -LiteralPath $clockError) { throw (Get-Content -LiteralPath $clockError -Raw) }
        if ($worker.HasExited -or $timer.Elapsed.TotalSeconds -ge 10) { throw 'The clock worker did not confirm the requested date.' }
        Start-Sleep -Milliseconds 200
    }
    if ([DateTime]::Today -ne $target.Date) { throw 'Windows did not stay on the requested date.' }
    Start-Process explorer.exe -ArgumentList 'shell:AppsFolder\Microsoft.MicrosoftMahjong_8wekyb3d8bbwe!App' -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $dateOption = if ($Day) { '--date "{0:yyyy-MM}-{1:00}"' -f $target, $Day } else { '--all-unfinished' }
    $gameArguments = '"{0}" daily {1} --theme tranquility --style standard --activate --timeout-seconds 45 --backtracks 45 --restarts {2} --output "{3}"' -f $dll, $dateOption, $Restarts, $attempt
    if ($Hints) { $gameArguments += ' --hints' }
    if ($McAssist) { $gameArguments += ' --mc-assist' }
    $game = Start-Process dotnet -PassThru -WindowStyle Hidden -ArgumentList $gameArguments -RedirectStandardOutput (Join-Path $attempt 'solver.json') -RedirectStandardError (Join-Path $attempt 'solver.log')
    Write-Output $attempt
    while (-not $game.WaitForExit(500)) {
        if ($worker.HasExited -or [DateTime]::Today -ne $target.Date -or $timer.Elapsed.TotalSeconds -ge ($BudgetSeconds - 10)) {
            throw 'The test clock window ended. The calendar can resume from the recorded results.'
        }
    }
    $status = $game.ExitCode
}
finally {
    if ($game -and -not $game.HasExited) { $game.Kill(); $game.WaitForExit() }
    New-Item -ItemType File -Path (Join-Path $attempt 'clock-release.flag') -Force | Out-Null
    if ($worker) { $null = $worker.WaitForExit(8000) }
    if ($ownsClock) { $clockLock.ReleaseMutex() }
    $clockLock.Dispose()
    if ((Test-Path -LiteralPath (Join-Path $attempt 'clock-active.txt')) -and
        -not (Test-Path -LiteralPath (Join-Path $attempt 'clock-restored.json'))) {
        throw 'The clock worker did not confirm restoration. Inspect the Windows clock before starting another month.'
    }
}
exit $status
