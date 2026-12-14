# Runs every test in Release on a CI runner. Each failed test is also written as a GitHub error annotation with the
# lines that follow it (assertion and stack), so a failure can be read from the run summary without the raw log.
$ErrorActionPreference = 'Continue'
$output = & dotnet test ProjectWorkspaceExplorer.slnx -c Release --no-build 2>&1 | ForEach-Object { "$_" }
$code = $LASTEXITCODE
$output | Write-Output
$lines = @($output)
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^\s*(?:failed|\uC2E4\uD328)\s+(\S+)') {
        $detail = ($lines[$i..([Math]::Min($i + 12, $lines.Count - 1))] | ForEach-Object { $_.TrimEnd() }) -join "`n"
        $escaped = $detail.Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')
        Write-Output "::error title=Test failed: $($Matches[1])::$escaped"
    }
}
exit $code
