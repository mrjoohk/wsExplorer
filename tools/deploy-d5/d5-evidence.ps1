<#
.SYNOPSIS
  D5 시험 증거를 reports\deploy-d5\<날짜>에 모읍니다. 배포한 PC에서 저장소 루트를 현재 폴더로 두고 실행합니다.

.DESCRIPTION
  1. 앱 데이터의 deploy\runs\*.json(실행 기록)과 deploy\profiles.json을 복사합니다.
     accounts.json(암호문)과 account.ini(평문 비밀번호)는 복사하지 않습니다.
  2. AT-030: account.ini의 비밀번호와 -ExtraSecret으로 입력한 비밀번호가 앱이 쓴 파일(account.ini 제외)에
     UTF-8·UTF-16으로 들어 있는지 검사합니다. 결과에는 파일 이름과 건수만 남기고 비밀번호는 남기지 않습니다.
  3. -SourceReport와 -TargetReports를 주면 파일별 해시를 비교해 compare-<PC>.json을 만듭니다.

.EXAMPLE
  .\tools\deploy-d5\d5-evidence.ps1 -SourceReport $HOME\pwe-d5-source\d5-source-*.json -TargetReports .\reports\deploy-d5\2026-12-10\targets\*.json
#>
param(
    [string]$DataRoot = (Join-Path $env:LOCALAPPDATA 'ProjectWorkspaceExplorer'),
    [string]$OutDir = (Join-Path 'reports\deploy-d5' (Get-Date -Format 'yyyy-MM-dd')),
    [string]$SourceReport,
    [string[]]$TargetReports,
    [switch]$ExtraSecret
)
$ErrorActionPreference = 'Stop'
$deploy = Join-Path $DataRoot 'deploy'
if (-not (Test-Path -LiteralPath $deploy)) { throw "앱 배포 데이터 폴더가 없습니다: $deploy" }
New-Item -ItemType Directory -Force -Path (Join-Path $OutDir 'runs') | Out-Null

# 1. Run records and profiles.
$runs = @(Get-ChildItem -LiteralPath (Join-Path $deploy 'runs') -Filter '*.json' -File -ErrorAction SilentlyContinue)
foreach ($run in $runs) { Copy-Item -LiteralPath $run.FullName -Destination (Join-Path $OutDir 'runs') -Force }
$profiles = Join-Path $deploy 'profiles.json'
if (Test-Path -LiteralPath $profiles) { Copy-Item -LiteralPath $profiles -Destination $OutDir -Force }
Write-Host "실행 기록 $($runs.Count)개를 복사했습니다."

# 2. Secret scan (AT-030). Secrets stay in memory only.
$secrets = New-Object System.Collections.Generic.List[string]
$ini = Join-Path $deploy 'account.ini'
if (Test-Path -LiteralPath $ini) {
    foreach ($line in [IO.File]::ReadAllLines($ini)) {
        $trimmed = $line.Trim()
        if ($trimmed -match '^(password|pwd)\s*=(.*)$') {
            $value = $Matches[2].Trim()
            if ($value.Length -ge 2 -and $value.StartsWith('"') -and $value.EndsWith('"')) { $value = $value.Substring(1, $value.Length - 2) }
            if ($value.Length -gt 0) { $secrets.Add($value) }
        }
    }
}
if ($ExtraSecret) {
    while ($true) {
        $secure = Read-Host '계정 관리 창에서 입력한 비밀번호(검사용, 화면에 보이지 않음. 끝내려면 빈 값 Enter)' -AsSecureString
        if ($secure.Length -eq 0) { break }
        $ptr = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($secure)
        try { $secrets.Add([Runtime.InteropServices.Marshal]::PtrToStringUni($ptr)) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($ptr) }
    }
}
$scanned = @(Get-ChildItem -LiteralPath $DataRoot -Recurse -Force -File | Where-Object { $_.FullName -ne $ini -and $_.Length -le 64MB })
$hits = New-Object System.Collections.Generic.List[string]
$unreadable = New-Object System.Collections.Generic.List[string]
foreach ($file in $scanned) {
    $relative = $file.FullName.Substring($DataRoot.Length + 1)
    try { $bytes = [IO.File]::ReadAllBytes($file.FullName) } catch { $unreadable.Add($relative); continue }
    $texts = @([Text.Encoding]::UTF8.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes))
    # UTF-16 text may start at an odd byte offset inside a binary file.
    if ($bytes.Length -gt 1) { $texts += [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
    foreach ($secret in $secrets) {
        if (@($texts | Where-Object { $_.Contains($secret) }).Count -gt 0) { $hits.Add($relative); break }
    }
}
$accountsOk = $true
$accountsFile = Join-Path $deploy 'accounts.json'
if (Test-Path -LiteralPath $accountsFile) {
    $doc = Get-Content -LiteralPath $accountsFile -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($account in @($doc.accounts)) {
        # Every DPAPI blob starts with these bytes in Base64.
        if ($account.protectedPassword -and -not $account.protectedPassword.StartsWith('AQAAANCMnd8BFdERjHoAwE/Cl+s')) { $accountsOk = $false }
    }
}
$scan = [ordered]@{
    kind = 'pwe-d5-secret-scan'
    createdUtc = [DateTime]::UtcNow.ToString('o')
    passwordsChecked = $secrets.Count
    filesScanned = $scanned.Count
    filesWithPlainPassword = @($hits)
    filesNotReadable = @($unreadable)
    accountsJsonOnlyDpapi = $accountsOk
    note = 'account.ini 자체는 사용자가 평문으로 두기로 한 파일이라 검사에서 뺐습니다(ADR-016 보완).'
}
$scan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $OutDir 'secret-scan.json') -Encoding UTF8
$secrets.Clear()
if ($hits.Count -eq 0) { Write-Host "평문 비밀번호 검사: 비밀번호 $($scan.passwordsChecked)개, 파일 $($scanned.Count)개, 발견 0건" }
else { Write-Warning "평문 비밀번호가 든 파일 $($hits.Count)개: $($hits -join ', ')" }

# 3. Source/target comparison.
if ($SourceReport -and $TargetReports) {
    $source = Get-Content -LiteralPath (Resolve-Path $SourceReport | Select-Object -First 1).Path -Raw -Encoding UTF8 | ConvertFrom-Json
    $sourceByPath = @{}
    foreach ($f in $source.files) { $sourceByPath[$f.path.ToLowerInvariant()] = $f }
    foreach ($targetPath in (Resolve-Path $TargetReports | ForEach-Object { $_.Path })) {
        $target = Get-Content -LiteralPath $targetPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $targetByPath = @{}
        foreach ($f in $target.files) { $targetByPath[$f.path.ToLowerInvariant()] = $f }
        $rows = @()
        foreach ($f in $source.files) {
            $t = $targetByPath[$f.path.ToLowerInvariant()]
            $state = if (-not $t) { 'missing' } elseif ($t.sha256 -eq $f.sha256) { 'identical' } else { 'different' }
            $rows += [ordered]@{ path = $f.path; state = $state; targetLastWriteUtc = $(if ($t) { $t.lastWriteUtc } else { $null }); sourceLastWriteUtc = $f.lastWriteUtc }
        }
        foreach ($t in $target.files) {
            if (-not $sourceByPath.ContainsKey($t.path.ToLowerInvariant())) {
                $rows += [ordered]@{ path = $t.path; state = $(if ($t.leftoverTemp) { 'leftover-temp' } else { 'target-only' }); targetLastWriteUtc = $t.lastWriteUtc; sourceLastWriteUtc = $null }
            }
        }
        $out = Join-Path $OutDir ("compare-{0}.json" -f $target.computer)
        [ordered]@{ kind = 'pwe-d5-compare'; computer = $target.computer; targetReport = (Split-Path -Leaf $targetPath); files = $rows } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $out -Encoding UTF8
        $summary = $rows | Group-Object { $_.state } | ForEach-Object { "$($_.Name) $($_.Count)" }
        Write-Host ("{0}: {1}" -f $target.computer, ($summary -join ', '))
    }
}
Write-Host "증거 폴더: $OutDir"
