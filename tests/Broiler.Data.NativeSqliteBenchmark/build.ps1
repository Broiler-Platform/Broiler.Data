# Reproducible Release build script for Native SQLite C API Benchmark
# Links directly against the exact e_sqlite3.dll shipped with Microsoft.Data.Sqlite
$ErrorActionPreference = "Stop"

$benchDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$managedBin = Join-Path $benchDir "..\Broiler.Data.Benchmark\bin\Release\net10.0\runtimes\win-x64\native\e_sqlite3.dll"
if (-not (Test-Path $managedBin)) {
    throw "e_sqlite3.dll not found at '$managedBin'. Build Broiler.Data.Benchmark in Release first."
}

$outDir = Join-Path $benchDir "bin\Release"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
Copy-Item $managedBin (Join-Path $outDir "e_sqlite3.dll") -Force

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) {
    throw "MSVC x64 build tools not found."
}
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"

$defPath = Join-Path $benchDir "e_sqlite3.def"
$libPath = Join-Path $outDir "e_sqlite3.lib"
$srcPath = Join-Path $benchDir "sqlite_bench.c"
$exePath = Join-Path $outDir "sqlite_bench.exe"

$cmd = "`"$vcvars`" >nul && lib /nologo /def:`"$defPath`" /machine:x64 /out:`"$libPath`" && cl /nologo /O2 /DNDEBUG /W4 /utf-8 /Fo:`"$outDir\\`" `"$srcPath`" `"$libPath`" psapi.lib /Fe:`"$exePath`""
cmd /c $cmd
if ($LASTEXITCODE -ne 0) {
    throw "Native SQLite C benchmark build failed with exit code $LASTEXITCODE."
}

Write-Host "Built native benchmark: $exePath"
