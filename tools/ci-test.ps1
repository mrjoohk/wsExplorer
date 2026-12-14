# Runs every test in Release on a CI runner. Each failed test is also written as a GitHub annotation with the lines
# that follow it (assertion and stack), so a failure can be read from the run summary without the raw log.
# Some timing-based tests (folder sizes, UI waits) can time out on a busy runner. When the first run has failed tests,
# the whole run is repeated once: failures of the first run stay visible as warnings, and only failures of the second
# run fail the job. A crashed or aborted run (no "failed <test>" line) is not repeated; its last lines are annotated.
$ErrorActionPreference = 'Continue'

function Write-Annotation([string]$level, [string]$title, [string[]]$detail) {
    $text = (($detail | ForEach-Object { $_.TrimEnd() }) -join "`n").Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')
    Write-Host "::${level} title=$title::$text"
}

function Invoke-Tests([string]$level, [string]$label) {
    $output = & dotnet test ProjectWorkspaceExplorer.slnx -c Release --no-build --no-ansi --no-progress 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    # Write-Host, not the pipeline: anything written to the pipeline would become part of the return value.
    $output | ForEach-Object { Write-Host $_ }
    # Terminal colour codes would hide the words matched below.
    $lines = @($output | ForEach-Object { $_ -replace "$([char]27)\[[0-9;]*[A-Za-z]", '' })
    $found = 0
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^\s*(?:failed|\uC2E4\uD328)\s+(\S+)') {
            $found++
            Write-Annotation $level "${label}: $($Matches[1])" $lines[$i..([Math]::Min($i + 14, $lines.Count - 1))]
        }
    }
    if ($code -ne 0 -and $found -eq 0) {
        Write-Annotation 'error' "Test run failed (exit $code)" $lines[([Math]::Max(0, $lines.Count - 40))..($lines.Count - 1)]
    }
    return [pscustomobject]@{ Code = $code; Failed = $found }
}

$first = Invoke-Tests 'warning' 'Failed on the first run'
if ($first.Code -eq 0) { exit 0 }
if ($first.Failed -eq 0) { exit $first.Code }
Write-Output "First run: $($first.Failed) failed test(s). Running all tests once more."
$second = Invoke-Tests 'error' 'Test failed'
exit $second.Code
