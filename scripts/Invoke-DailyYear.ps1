param(
    [ValidateRange(2000, 2099)][int] $Year = 2026,
    [ValidateRange(1, 12)][int] $FirstMonth = 1,
    [ValidateRange(1, 12)][int] $LastMonth = 12,
    [ValidateRange(60, 36000)][int] $MonthBudgetSeconds = 10800,
    [string] $Output = (Join-Path ([IO.Path]::GetTempPath()) "MahjongPilot/year-$Year")
)

$ErrorActionPreference = 'Stop'
if ($FirstMonth -gt $LastMonth) { throw 'FirstMonth must precede or equal LastMonth.' }
$root = (New-Item -ItemType Directory -Path $Output -Force).FullName
$monthRunner = Join-Path $PSScriptRoot 'Invoke-DailyMonth.ps1'
$modes = 'DailyClassic', 'LightningTiles', 'ScoreAttack', 'GoldenTiles', 'MatchAttack'
$yearReport = Join-Path $root 'year-report.json'
$months = [ordered]@{}
if (Test-Path -LiteralPath $yearReport) {
    $prior = Get-Content -LiteralPath $yearReport -Raw | ConvertFrom-Json
    if ($prior.Year -ne $Year) { throw 'The output directory contains a report for a different year.' }
    foreach ($record in $prior.Months) { $months[$record.Month] = $record }
}

foreach ($month in $FirstMonth..$LastMonth) {
    $monthName = '{0:0000}-{1:00}' -f $Year, $month
    if ($months[$monthName].Status -eq 'complete') { continue }
    $attempt = Join-Path $root "$monthName/$(New-Guid)"
    $status = 'incomplete'
    $confirmed = 0
    $failure = $null
    $monthExitCode = 2
    $expected = [DateTime]::DaysInMonth($Year, $month) * $modes.Count
    try {
        & $monthRunner -Year $Year -Month $month -BudgetSeconds $MonthBudgetSeconds -Output $attempt
        $monthExitCode = $LASTEXITCODE
    }
    catch {
        $failure = $_.Exception.Message
        Write-Host "$monthName $failure"
    }
    $reportPath = Join-Path $attempt 'daily-report.json'
    if (Test-Path -LiteralPath $reportPath) {
        $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
        $wins = @($report.Results | Where-Object {
            $_.Status -in 'completed', 'alreadyComplete' -and $_.Date -like "$monthName-*" -and $_.Mode -in $modes
        } | Group-Object Date, Mode)
        $confirmed = $wins.Count
        if ($report.Status -eq 'complete' -and $report.Month -eq $monthName -and $confirmed -eq $expected) {
            $status = 'complete'
        }
        if ($report.Reason) { $failure = $report.Reason }
    }
    $months[$monthName] = [pscustomobject]@{
        Month = $monthName
        Status = $status
        Confirmed = $confirmed
        Expected = $expected
        Directory = $attempt
        Reason = $failure
    }
    $pending = Join-Path $root 'year-report.tmp'
    @{
        Year = $Year
        Expected = [int](($FirstMonth..$LastMonth | ForEach-Object { [DateTime]::DaysInMonth($Year, $_) } | Measure-Object -Sum).Sum) * $modes.Count
        Confirmed = [int](($months.Values | Measure-Object Confirmed -Sum).Sum)
        Months = @($months.Values)
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pending
    Move-Item -LiteralPath $pending -Destination $yearReport -Force
    Write-Host "$monthName $confirmed/$expected confirmed."
    if ($monthExitCode -eq 130) { exit 130 }
    if ((Test-Path -LiteralPath (Join-Path $attempt 'clock-active.txt')) -and
        -not (Test-Path -LiteralPath (Join-Path $attempt 'clock-restored.json'))) { exit 2 }
}

Write-Output $yearReport
$requested = @($FirstMonth..$LastMonth | ForEach-Object { '{0:0000}-{1:00}' -f $Year, $_ })
if (@($requested | Where-Object { $months[$_].Status -ne 'complete' }).Count -ne 0) { exit 1 }
