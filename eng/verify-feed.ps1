# Check the complete release before restoring it with an isolated consumer.
[CmdletBinding()]
param(
    [string] $Packages = 'artifacts'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem
$packagePath = (Resolve-Path $Packages).Path
$archives = @(Get-ChildItem -LiteralPath $packagePath -Filter *.nupkg)
if (!$archives.Count) { throw 'No packages to validate.' }
$projects = @{}
foreach ($project in Get-ChildItem (Join-Path $PSScriptRoot '../src/*/*.csproj')) {
    $projects.Add($project.BaseName, $project.FullName)
}
$packageIds = @()
$releaseVersion = $null
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("broiler-feed-check-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $scratch | Out-Null
$references = @()
$mappings = @()
foreach ($archive in $archives) {
    $zip = [IO.Compression.ZipFile]::OpenRead($archive.FullName)
    try {
        $entry = @($zip.Entries | Where-Object FullName -like '*.nuspec')[0]
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml] $nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $metadata = $nuspec.package.metadata
        $packageId = $metadata.id
        if (!$projects.ContainsKey($packageId) -or $packageId -in $packageIds) {
            throw "Unexpected or duplicate package ID: $packageId."
        }
        $packageIds += $packageId
        if ($null -eq $releaseVersion) { $releaseVersion = $metadata.version }
        if ($metadata.version -ne $releaseVersion) {
            throw "$($archive.Name) must use release version $releaseVersion."
        }
        [xml] $project = Get-Content -LiteralPath $projects[$packageId] -Raw
        $dependencies = @($metadata.SelectNodes("./*[local-name()='dependencies']/*[local-name()='group']/*[local-name()='dependency']"))
        foreach ($reference in $project.SelectNodes('/Project/ItemGroup/ProjectReference')) {
            $dependencyId = [IO.Path]::GetFileNameWithoutExtension($reference.Include.Replace('\', '/'))
            $dependency = $dependencies | Where-Object { $_.id -eq $dependencyId }
            if ($null -eq $dependency -or $dependency.version -ne $releaseVersion) {
                throw "$($archive.Name) must depend on $dependencyId at $releaseVersion."
            }
        }
        foreach ($asset in @('README.md', 'icon.png', "lib/net10.0/$packageId.dll", "lib/net10.0/$packageId.xml")) {
            if ($null -eq $zip.GetEntry($asset)) { throw "$($archive.Name) is missing $asset." }
        }
        if ($metadata.readme -ne 'README.md' -or $metadata.icon -ne 'icon.png') {
            throw "$($archive.Name) has incorrect README or icon metadata."
        }
        $symbols = [IO.Compression.ZipFile]::OpenRead([IO.Path]::ChangeExtension($archive.FullName, '.snupkg'))
        try {
            if ($null -eq $symbols.GetEntry("lib/net10.0/$packageId.pdb")) {
                throw "$($archive.BaseName).snupkg is missing $packageId.pdb."
            }
        } finally { $symbols.Dispose() }
        $id = [Security.SecurityElement]::Escape($packageId)
        $version = [Security.SecurityElement]::Escape($metadata.version)
        $references += "    <PackageReference Include=`"$id`" Version=`"[$version]`" />"
        $mappings += "      <package pattern=`"$id`" />"
    } finally { $zip.Dispose() }
}
if ($packageIds.Count -ne $projects.Count) {
    $missingIds = $projects.Keys | Where-Object { $_ -notin $packageIds }
    throw "Missing packages: $($missingIds -join ', ')."
}
$escapedPath = [Security.SecurityElement]::Escape($packagePath)
@"
<configuration>
  <packageSources>
    <clear />
    <add key="release" value="$escapedPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <disabledPackageSources><clear /></disabledPackageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="release">
$($mappings -join "`n")
    </packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content (Join-Path $scratch 'NuGet.config') -Encoding utf8
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
$($references -join "`n")
  </ItemGroup>
</Project>
"@ | Set-Content (Join-Path $scratch 'Consumer.csproj') -Encoding utf8
# An isolated cache prevents installed developer packages from hiding feed gaps.
& dotnet restore (Join-Path $scratch 'Consumer.csproj') --configfile (Join-Path $scratch 'NuGet.config') --packages (Join-Path $scratch 'packages') --no-http-cache --nologo
if ($LASTEXITCODE -ne 0) { throw "Consumer restore failed. Check feed access and publish missing dependencies first. Diagnostics: $scratch" }
Write-Host "Verified package contents and isolated consumer restore for $($archives.Count) packages."
