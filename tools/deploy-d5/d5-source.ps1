<#
.SYNOPSIS
  D5 배포 시험용 원본 폴더를 만들거나 목록을 저장합니다. 배포하는 PC(이 앱을 실행하는 PC)에서 실행합니다.

.DESCRIPTION
  Create  원본 폴더 <Root>\app을 만듭니다. d5-target.ps1 Reset 상태와 짝을 이루어 판정이 하나씩 나오게 합니다.
          new.txt(새 파일) changed.txt(바뀜) same.txt(같음) newer.txt(대상이 최신) conflict.txt(충돌)
          readonly.txt·locked.dll(교체 실패 시험) bin\a.dll(하위 폴더) bin\b.pdb(필터 !*.pdb로 제외) big.bin(취소·단절 시험)
  Report  원본 파일 목록(크기·수정 시각·SHA-256)을 JSON으로 저장합니다.

.EXAMPLE
  .\d5-source.ps1 -Action Create -BigFileMB 512
#>
param(
    [ValidateSet('Create', 'Report')]
    [string]$Action = 'Create',
    [string]$Root = (Join-Path $env:USERPROFILE 'pwe-d5-source'),
    [int]$BigFileMB = 256,
    [string]$ReportPath
)
$ErrorActionPreference = 'Stop'
$app = Join-Path $Root 'app'
$sameTimeUtc = [DateTime]::SpecifyKind([DateTime]'2026-01-01T00:00:00', 'Utc')

function Write-Fixture([string]$relative, [string]$text, [Nullable[DateTime]]$timeUtc) {
    $path = Join-Path $app $relative
    $dir = Split-Path -Parent $path
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
    if ($null -ne $timeUtc) { [IO.File]::SetLastWriteTimeUtc($path, [DateTime]$timeUtc) }
}

switch ($Action) {
    'Create' {
        if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
        New-Item -ItemType Directory -Path $app | Out-Null
        $now = [DateTime]::UtcNow
        Write-Fixture 'new.txt' "source-new`r`n" $now
        Write-Fixture 'changed.txt' "source-changed-content`r`n" $now
        Write-Fixture 'same.txt' "same`r`n" $sameTimeUtc
        Write-Fixture 'newer.txt' "source-content`r`n" $now
        Write-Fixture 'conflict.txt' "source file where the target has a folder`r`n" $now
        Write-Fixture 'readonly.txt' "source-readonly-new`r`n" $now
        Write-Fixture 'locked.dll' "source-locked-new`r`n" $now
        Write-Fixture 'bin\a.dll' "source-a-dll`r`n" $now
        Write-Fixture 'bin\b.pdb' "excluded by the !*.pdb filter`r`n" $now
        # Random bytes so the copy takes long enough to cancel or pull the cable mid-file.
        $big = Join-Path $app 'big.bin'
        $buffer = New-Object byte[] (1MB)
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        $stream = [IO.File]::Create($big)
        try { for ($i = 0; $i -lt $BigFileMB; $i++) { $rng.GetBytes($buffer); $stream.Write($buffer, 0, $buffer.Length) } }
        finally { $stream.Dispose(); $rng.Dispose() }
        Write-Host "원본을 만들었습니다: $app"
        Write-Host "배포 창: [폴더 추가]로 이 app 폴더를 넣고 '내용만'을 켜세요. 파일 필터: !*.pdb  대상 경로: pwe-d5\app"
    }
    'Report' {
        if (-not $ReportPath) { $ReportPath = Join-Path $Root ("d5-source-{0:yyyyMMdd-HHmmss}.json" -f (Get-Date)) }
        $files = @(Get-ChildItem -LiteralPath $app -Recurse -Force -File | ForEach-Object {
            [ordered]@{
                path = $_.FullName.Substring($app.Length + 1)
                size = $_.Length
                lastWriteUtc = $_.LastWriteTimeUtc.ToString('o')
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        })
        [ordered]@{ kind = 'pwe-d5-source'; computer = $env:COMPUTERNAME; createdUtc = [DateTime]::UtcNow.ToString('o'); folder = $app; files = $files } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $ReportPath -Encoding UTF8
        Write-Host "원본 목록을 저장했습니다: $ReportPath"
    }
}
