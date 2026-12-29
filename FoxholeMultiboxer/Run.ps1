$ErrorActionPreference = 'Stop'
$published = Join-Path $PSScriptRoot '..\FoxholeMultiboxer.exe'
if (Test-Path -LiteralPath $published) {
    Start-Process -FilePath $published
    return
}
$localDotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$sdkVersions = & $dotnet --list-sdks
if (-not ($sdkVersions | Where-Object { $_ -match '^10\.' })) {
    throw 'No published Foxhole Multiboxer app was found and the .NET 10 SDK is unavailable. Run Build.ps1 after installing SDK 10.'
}
& $dotnet run --project (Join-Path $PSScriptRoot 'src\FoxholeMultiboxer\FoxholeMultiboxer.csproj') -c Release
