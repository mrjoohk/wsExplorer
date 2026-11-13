param([string]$DataRoot)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$arguments=@('run','--project',(Join-Path $projectRoot 'src/PWE.App/PWE.App.csproj'),'-c','Release')
if($DataRoot) { $arguments+=@('--','--data-root',$DataRoot) }
& (Join-Path $PSScriptRoot 'dotnet.ps1') @arguments
exit $LASTEXITCODE
