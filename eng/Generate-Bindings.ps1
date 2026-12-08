#requires -Version 5.1
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'NuGetVersion.psm1') -Force
$here = $PSScriptRoot
& (Join-Path $here 'Get-OpenSlide.ps1') -Platform current
Push-Location (Split-Path $here -Parent)
try { dotnet tool restore; if ($LASTEXITCODE) { throw 'dotnet tool restore failed' } } finally { Pop-Location }
Push-Location $here
try {
    $result = Invoke-CapturedCommand 'dotnet' @('ClangSharpPInvokeGenerator', '@GenerateOpenSlide.rsp')
    Write-Host $result.Output
    if ($result.ExitCode -ne 0 -or $result.Output -match 'Error:') { throw 'ClangSharp generation failed' }
} finally { Pop-Location }
