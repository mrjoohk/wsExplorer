param([switch]$Performance,[string]$PublishDirectory='artifacts/publish/win-x64')
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$publishRoot=[IO.Path]::GetFullPath((Join-Path $projectRoot $PublishDirectory)).TrimEnd([char]92)+[char]92
$runRoot=Join-Path $projectRoot ('artifacts/validation/'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runRoot -Force|Out-Null
$exe=Join-Path $publishRoot 'PWE.App.exe'
if(-not(Test-Path -LiteralPath $exe)){throw 'Publish the Windows x64 application first.'}
function Start-Validation([string]$mode,[string]$state,[string]$report) {
    $info=[Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $info.Environment['DOTNET_ROOT']=Join-Path $runRoot 'nonexistent-global-runtime'
    $info.Environment['DOTNET_MULTILEVEL_LOOKUP']='0'
    # Windows PowerShell 5.1 (.NET Framework) has no ArgumentList; the paths come from this script and never contain quotes.
    $info.Arguments=(@($mode,'--data-root',$state,'--report',$report)|ForEach-Object{'"'+$_+'"'}) -join ' '
    return [Diagnostics.Process]::Start($info)
}
$smokeReport=Join-Path $runRoot 'smoke.json'
$smoke=Start-Validation '--smoke-test' (Join-Path $runRoot 'smoke-state') $smokeReport
$null=$smoke.WaitForInputIdle(5000)
try{$runtimePath=($smoke.Modules|Where-Object ModuleName -eq 'coreclr.dll'|Select-Object -First 1 -ExpandProperty FileName)}catch{$runtimePath='not observed'}
if(-not $smoke.WaitForExit(45000)){throw "Smoke process $($smoke.Id) timed out."}
Get-Content -LiteralPath $smokeReport -Raw
if($smoke.ExitCode-ne0){exit $smoke.ExitCode}
# The app exits normally even when a smoke check fails; the report's status decides.
if((Get-Content -LiteralPath $smokeReport -Raw|ConvertFrom-Json).status -ne 'passed'){'SMOKE_FAILED';exit 1}
# A self-contained package must load its own runtime, not an installed one.
if($runtimePath -ne 'not observed' -and -not $runtimePath.StartsWith($publishRoot,[StringComparison]::OrdinalIgnoreCase)){"RUNTIME_OUTSIDE_PACKAGE=$runtimePath";exit 1}
$manifest=[ordered]@{SmokeReport=$smokeReport;RuntimePath=$runtimePath;RunRoot=$runRoot}
"SELF_CONTAINED_RUNTIME=$runtimePath"
if($Performance) {
    $perfReport=Join-Path $runRoot 'performance.json'
    $perf=Start-Validation '--performance-test' (Join-Path $runRoot 'perf-state') $perfReport
    $manifest.ProcessId=$perf.Id;$manifest.ReportPath=$perfReport
}
$manifest|ConvertTo-Json -Compress|Set-Content -LiteralPath (Join-Path $projectRoot '.tools/final-validation-run.json') -Encoding utf8
if($Performance) {
    "PERFORMANCE_PID=$($perf.Id)"
    if(-not $perf.WaitForExit(45000)){'PERFORMANCE_STILL_RUNNING';exit 0}
    Get-Content -LiteralPath $perfReport -Raw|ConvertFrom-Json|Select-Object status,metrics,dispatcherLagP95Ms,dispatcherLagMaxMs,privateBytes|ConvertTo-Json -Depth 5
    exit $perf.ExitCode
}
