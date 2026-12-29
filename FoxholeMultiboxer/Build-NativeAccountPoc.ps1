$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tools\NativeAccountPoc\NativeAccountPoc.csproj'
$output = Join-Path $PSScriptRoot 'publish\native-account-poc\win-x64'
$localDotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }

$sdkVersions = & $dotnet --list-sdks
if (-not ($sdkVersions | Where-Object { $_ -match '^10\.' })) {
    throw 'The .NET 10 SDK is required. Install the SDK, then run this script again.'
}

& $dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugSymbols=false `
    -p:DebugType=None `
    -p:NuGetAudit=false `
    -o $output
if ($LASTEXITCODE -ne 0) { throw "Native account proof-of-concept publish failed with exit code $LASTEXITCODE" }

Write-Host "Published the manual test harness to $output\NativeAccountPoc.exe"
