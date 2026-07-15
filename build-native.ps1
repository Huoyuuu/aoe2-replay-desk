$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $root 'native\AoE2ReplayDesk.cs'
$release = Join-Path $root 'release'
$output = Join-Path $release 'AoE2ReplayDesk.exe'
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path -LiteralPath $compiler)) {
    throw "C# compiler not found: $compiler"
}

New-Item -ItemType Directory -Path $release -Force | Out-Null

$compilerArgs = @(
    '/nologo'
    '/target:winexe'
    '/optimize+'
    '/debug-'
    '/platform:anycpu'
    '/codepage:65001'
    "/out:$output"
    '/reference:System.dll'
    '/reference:System.Core.dll'
    '/reference:System.Drawing.dll'
    '/reference:System.Windows.Forms.dll'
    '/reference:System.IO.Compression.dll'
    '/reference:System.IO.Compression.FileSystem.dll'
    $source
)

& $compiler @compilerArgs
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) {
    throw "csc.exe failed with exit code $exitCode"
}

$file = Get-Item -LiteralPath $output
Write-Host ("Built {0} ({1:N0} bytes)" -f $file.FullName, $file.Length)
