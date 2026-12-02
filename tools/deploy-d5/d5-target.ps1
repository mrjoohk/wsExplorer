<#
.SYNOPSIS
  D5 배포 시험용 대상 PC 준비·점검 스크립트. 대상 PC에서 실행합니다(Setup·Remove는 관리자 PowerShell).

.DESCRIPTION
  Setup      시험 폴더·공유(pwe-d5: 쓰기, pwe-d5-ro: 읽기 전용)를 만들고 시험 파일을 놓습니다.
  Reset      시험 파일을 처음 상태로 되돌립니다(app 폴더를 지우고 다시 만듦).
  NoConflict 충돌용 폴더(app\conflict.txt\)를 지워 배포가 막히지 않게 합니다.
  Lock       app\locked.dll을 다른 프로그램이 쓰는 것처럼 잠그고 Enter를 누를 때까지 유지합니다.
  Report     app 폴더의 파일 목록(크기·수정 시각·SHA-256·속성, 남은 임시 파일)을 JSON으로 저장합니다.
  Remove     공유와 시험 폴더를 지웁니다.

  계정은 만들지 않는 것이 기본입니다. -CreateUser를 주면 로컬 사용자를 만들며, 비밀번호는 화면에 보이지 않게 직접 입력합니다.

.EXAMPLE
  .\d5-target.ps1 -Action Setup -User deployuser -CreateUser -OpenFirewall
  .\d5-target.ps1 -Action Report
#>
param(
    [ValidateSet('Setup', 'Reset', 'NoConflict', 'Lock', 'Report', 'Remove')]
    [string]$Action = 'Setup',
    [string]$Root = 'C:\pwe-d5',
    [string]$User,
    [switch]$CreateUser,
    [switch]$OpenFirewall,
    [string]$ReportPath
)
$ErrorActionPreference = 'Stop'
$share = Join-Path $Root 'share'
$shareRo = Join-Path $Root 'share-ro'
$app = Join-Path $share 'app'
# Fixed time shared with d5-source.ps1 so same.txt compares as Same.
$sameTimeUtc = [DateTime]::SpecifyKind([DateTime]'2026-01-01T00:00:00', 'Utc')

function Assert-Admin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "관리자 PowerShell에서 실행하세요 ($Action)."
    }
}

function Write-Fixture([string]$relative, [string]$text, [Nullable[DateTime]]$timeUtc) {
    $path = Join-Path $app $relative
    $dir = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
    # PowerShell unwraps Nullable, so the value is a DateTime here.
    if ($null -ne $timeUtc) { [IO.File]::SetLastWriteTimeUtc($path, [DateTime]$timeUtc) }
}

function Reset-Fixtures {
    if (Test-Path -LiteralPath $app) {
        Get-ChildItem -LiteralPath $app -Recurse -Force -File | ForEach-Object { $_.IsReadOnly = $false }
        Remove-Item -LiteralPath $app -Recurse -Force
    }
    New-Item -ItemType Directory -Path $app | Out-Null
    # Old fixed time: these stay "Changed" (not "TargetNewer") whenever the source was created.
    $oldTimeUtc = [DateTime]::SpecifyKind([DateTime]'2025-01-01T00:00:00', 'Utc')
    Write-Fixture 'changed.txt' "target-old`r`n" $oldTimeUtc
    Write-Fixture 'same.txt' "same`r`n" $sameTimeUtc
    # Different content and a newer time than the source: TargetNewer (overwritten with a warning).
    Write-Fixture 'newer.txt' "target-newer-content`r`n" ([DateTime]::UtcNow.AddDays(1))
    # Sizes differ from the source on purpose, so these are Changed whatever the clocks say.
    Write-Fixture 'readonly.txt' "target-readonly-old-version`r`n" $oldTimeUtc
    (Get-Item -LiteralPath (Join-Path $app 'readonly.txt')).IsReadOnly = $true
    Write-Fixture 'locked.dll' "target-locked-old-version`r`n" $oldTimeUtc
    Write-Fixture 'target-only.txt' "only on the target; deployment must keep this file`r`n" $null
    # A folder where the source has a file: Conflict, which blocks this target until NoConflict.
    New-Item -ItemType Directory -Path (Join-Path $app 'conflict.txt') | Out-Null
    Write-Host "시험 파일을 처음 상태로 만들었습니다: $app"
}

function Grant-Access([string]$path, [string]$rights) {
    if (-not $User) { return }
    $acl = Get-Acl -LiteralPath $path
    $rule = New-Object Security.AccessControl.FileSystemAccessRule($User, $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $path -AclObject $acl
}

switch ($Action) {
    'Setup' {
        Assert-Admin
        if ($CreateUser) {
            if (-not $User) { throw '-CreateUser에는 -User 이름이 필요합니다.' }
            $name = $User -replace '^\.\\', ''
            if (-not (Get-LocalUser -Name $name -ErrorAction SilentlyContinue)) {
                $password = Read-Host "로컬 사용자 '$name'의 비밀번호(화면에 보이지 않음)" -AsSecureString
                New-LocalUser -Name $name -Password $password -PasswordNeverExpires -AccountNeverExpires -Description 'PWE D5 deployment test' | Out-Null
                Write-Host "로컬 사용자 '$name'을(를) 만들었습니다. account.ini에는 .\$name 또는 $env:COMPUTERNAME\$name으로 적습니다."
            } else { Write-Host "로컬 사용자 '$name'이(가) 이미 있습니다." }
        }
        foreach ($dir in @($Root, $share, $shareRo)) { if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null } }
        Grant-Access $share 'Modify'
        Grant-Access $shareRo 'ReadAndExecute'
        $who = if ($User) { $User } else { 'Everyone' }
        if (-not (Get-SmbShare -Name 'pwe-d5' -ErrorAction SilentlyContinue)) { New-SmbShare -Name 'pwe-d5' -Path $share -ChangeAccess $who | Out-Null }
        if (-not (Get-SmbShare -Name 'pwe-d5-ro' -ErrorAction SilentlyContinue)) { New-SmbShare -Name 'pwe-d5-ro' -Path $shareRo -ReadAccess $who | Out-Null }
        if ($OpenFirewall) { Enable-NetFirewallRule -DisplayGroup '파일 및 프린터 공유' -ErrorAction SilentlyContinue; Enable-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -ErrorAction SilentlyContinue }
        Reset-Fixtures
        Write-Host ''
        Write-Host "공유: \\$env:COMPUTERNAME\pwe-d5 (쓰기), \\$env:COMPUTERNAME\pwe-d5-ro (읽기 전용)"
        Write-Host "배포 창의 대상 경로: pwe-d5\app  (읽기 전용 공유 시험: pwe-d5-ro)"
        Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } |
            ForEach-Object { Write-Host "이 PC의 IP: $($_.IPAddress)" }
    }
    'Reset' { Reset-Fixtures }
    'NoConflict' {
        $conflict = Join-Path $app 'conflict.txt'
        if (Test-Path -LiteralPath $conflict -PathType Container) { Remove-Item -LiteralPath $conflict -Recurse -Force; Write-Host '충돌용 폴더를 지웠습니다.' }
        else { Write-Host '충돌용 폴더가 없습니다.' }
    }
    'Lock' {
        $path = Join-Path $app 'locked.dll'
        $stream = [IO.File]::Open($path, 'Open', 'Read', 'None')
        try { Read-Host "locked.dll을 잠갔습니다. 배포를 마친 뒤 Enter를 누르면 풉니다" | Out-Null }
        finally { $stream.Dispose() }
    }
    'Report' {
        if (-not $ReportPath) { $ReportPath = Join-Path $Root ("d5-target-{0}-{1:yyyyMMdd-HHmmss}.json" -f $env:COMPUTERNAME, (Get-Date)) }
        $files = @()
        if (Test-Path -LiteralPath $app) {
            $files = @(Get-ChildItem -LiteralPath $app -Recurse -Force -File | ForEach-Object {
                $hash = $null
                try { $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } catch { $hash = 'unreadable' }
                [ordered]@{
                    path = $_.FullName.Substring($app.Length + 1)
                    size = $_.Length
                    lastWriteUtc = $_.LastWriteTimeUtc.ToString('o')
                    sha256 = $hash
                    readOnly = $_.IsReadOnly
                    leftoverTemp = ($_.Name -like '.*.pwe-deploy-*.tmp' -or $_.Name -like '.pwe-probe-*.tmp')
                }
            })
        }
        $report = [ordered]@{
            kind = 'pwe-d5-target'
            computer = $env:COMPUTERNAME
            createdUtc = [DateTime]::UtcNow.ToString('o')
            folder = $app
            files = $files
        }
        $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
        Write-Host "보고서를 저장했습니다: $ReportPath  (배포한 PC의 reports\deploy-d5\<날짜>\targets 폴더로 옮겨 주세요)"
        $temps = @($files | Where-Object { $_.leftoverTemp })
        if ($temps.Count -gt 0) { Write-Host "남은 임시 파일 $($temps.Count)개: $(($temps | ForEach-Object { $_.path }) -join ', ')" }
    }
    'Remove' {
        Assert-Admin
        foreach ($name in @('pwe-d5', 'pwe-d5-ro')) { if (Get-SmbShare -Name $name -ErrorAction SilentlyContinue) { Remove-SmbShare -Name $name -Force } }
        if (Test-Path -LiteralPath $Root) {
            Get-ChildItem -LiteralPath $Root -Recurse -Force -File | ForEach-Object { $_.IsReadOnly = $false }
            Remove-Item -LiteralPath $Root -Recurse -Force
        }
        Write-Host '공유와 시험 폴더를 지웠습니다. -CreateUser로 만든 로컬 사용자는 직접 지우세요(Remove-LocalUser).'
    }
}
