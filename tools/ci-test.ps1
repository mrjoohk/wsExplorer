# Runs every test in Release on a CI runner. Each failed test is also written as a GitHub error annotation with the
# lines that follow it (assertion and stack), so a failure can be read from the run summary without the raw log.
# If the run fails without a recognisable "failed <test>" line (a crashed test host, an aborted run), the last lines of
# the output become the annotation instead.
$ErrorActionPreference = 'Continue'
$output = & dotnet test ProjectWorkspaceExplorer.slnx -c Release --no-build --no-ansi --no-progress 2>&1 | ForEach-Object { "$_" }
$code = $LASTEXITCODE
$output | Write-Output
# Terminal colour codes would hide the words matched below.
$lines = @($output | ForEach-Object { $_ -replace "$([char]27)\[[0-9;]*[A-Za-z]", '' })

function Write-Annotation([string]$title, [string[]]$detail) {
    $text = (($detail | ForEach-Object { $_.TrimEnd() }) -join "`n").Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')
    Write-Output "::error title=$title::$text"
}

$found = 0
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^\s*(?:failed|\uC2E4\uD328)\s+(\S+)') {
        $found++
        Write-Annotation "Test failed: $($Matches[1])" $lines[$i..([Math]::Min($i + 14, $lines.Count - 1))]
    }
}
if ($code -ne 0 -and $found -eq 0) {
    Write-Annotation "Test run failed (exit $code)" $lines[([Math]::Max(0, $lines.Count - 40))..($lines.Count - 1)]
}
exit $code
