<#
.SYNOPSIS
  Runs the pool tests that failed at random in the gate (task 1000) many times in a row while other test assemblies
  run in parallel, the load a full gate puts on a machine.

.EXAMPLE
  pwsh -File tools/stress/stress-pool-tests.ps1 -Runs 50

.NOTES
  Builds once, then runs the test dll with `dotnet test --no-build --filter` Runs times. Two background loops run
  the Cli and Web test assemblies (or any two named in -LoadProjects) until the stress runs end. Exit code 1 when any run fails.
#>
param(
    [int]$Runs = 50,
    [string]$Filter = 'DeltaAttempt|PoolOverlap|StaleRetriage',
    [string[]]$LoadProjects = @('tests/Autopilot.Cli.Tests', 'tests/Autopilot.Web.Tests'),
    [string]$Project = 'tests/Autopilot.Core.Tests'
)

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
dotnet build (Join-Path $root $Project) --nologo -v q | Out-Null
foreach ($p in $LoadProjects) { dotnet build (Join-Path $root $p) --nologo -v q | Out-Null }

$load = foreach ($p in $LoadProjects) {
    Start-Job -ArgumentList (Join-Path $root $p) -ScriptBlock {
        param($path)
        while ($true) { dotnet test $path --no-build --nologo 2>&1 | Out-Null }
    }
}

$failed = 0
try {
    for ($i = 1; $i -le $Runs; $i++) {
        $out = dotnet test (Join-Path $root $Project) --no-build --filter $Filter --blame-hang-timeout 4m --nologo 2>&1
        $ok = $LASTEXITCODE -eq 0
        if (-not $ok) { $failed++; $out | Select-Object -Last 30 }
        Write-Host ("run {0} of {1}: {2}" -f $i, $Runs, ($ok ? 'passed' : 'FAILED'))
    }
}
finally {
    $load | Stop-Job -PassThru | Remove-Job -Force
}

Write-Host "$($Runs - $failed) of $Runs runs passed, $failed failed"
exit ($failed -gt 0 ? 1 : 0)
