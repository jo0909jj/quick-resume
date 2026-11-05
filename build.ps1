param(
    [switch]$SkipSmokeTest,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$compilerCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$compiler = $compilerCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $compiler) {
    throw 'C# compiler for .NET Framework 4.x was not found. This MVP build does not require the .NET SDK, but does require Windows .NET Framework developer tools.'
}

$source = Join-Path $PSScriptRoot 'QuickResume.cs'
$icon = Join-Path $PSScriptRoot 'QuickResume.ico'
$manifest = Join-Path $PSScriptRoot 'QuickResume.exe.manifest'
$appConfig = Join-Path $PSScriptRoot 'QuickResume.exe.config'
if ([String]::IsNullOrWhiteSpace($OutputPath)) {
    $appOutput = Join-Path $PSScriptRoot 'QuickResume.exe'
}
elseif ([IO.Path]::IsPathRooted($OutputPath)) {
    $appOutput = [IO.Path]::GetFullPath($OutputPath)
}
else {
    $appOutput = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $OutputPath))
}
$appOutputConfig = $appOutput + '.config'
$smokeOutput = Join-Path $PSScriptRoot 'QuickResume.SmokeTest.exe'
$smokeConfig = $smokeOutput + '.config'
$references = @(
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll'
)

foreach ($requiredFile in @($source, $icon, $manifest, $appConfig)) {
    if (-not (Test-Path -LiteralPath $requiredFile)) {
        throw "Required project file was not found: $requiredFile"
    }
}

Write-Host 'Building QuickResume.exe...'
& $compiler /nologo /target:winexe ("/win32manifest:" + $manifest) ("/win32icon:" + $icon) ("/out:" + $appOutput) @references $source
if ($LASTEXITCODE -ne 0) {
    throw "Application build failed with exit code $LASTEXITCODE."
}
if (-not [String]::Equals($appConfig, $appOutputConfig, [StringComparison]::OrdinalIgnoreCase)) {
    Copy-Item -LiteralPath $appConfig -Destination $appOutputConfig -Force
}
Write-Host "Built: $appOutput"

if (-not $SkipSmokeTest) {
    $previousSmokeApp = $env:QUICKRESUME_SMOKE_APP
    try {
        Write-Host 'Building and running the process suspend/resume smoke test...'
        & $compiler /nologo /target:exe /define:QUICKRESUME_SMOKE_TEST ("/win32manifest:" + $manifest) ("/win32icon:" + $icon) ("/out:" + $smokeOutput) @references $source
        if ($LASTEXITCODE -ne 0) {
            throw "Smoke-test build failed with exit code $LASTEXITCODE."
        }
        Copy-Item -LiteralPath $appConfig -Destination $smokeConfig -Force
        $env:QUICKRESUME_SMOKE_APP = $appOutput
        & $smokeOutput
        if ($LASTEXITCODE -ne 0) {
            throw "Smoke test failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        if (Test-Path $smokeOutput) {
            Remove-Item -LiteralPath $smokeOutput -Force
        }
        if (Test-Path $smokeConfig) {
            Remove-Item -LiteralPath $smokeConfig -Force
        }
        $env:QUICKRESUME_SMOKE_APP = $previousSmokeApp
    }
}
