$ErrorActionPreference = 'Stop'
$localDotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { 'dotnet' }
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.packages'
$appProject = Join-Path $PSScriptRoot 'src\FoxholeMultiboxer\FoxholeMultiboxer.csproj'
$testProject = Join-Path $PSScriptRoot 'tests\FoxholeMultiboxer.Tests\FoxholeMultiboxer.Tests.csproj'
$destination = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\FoxholeMultiboxer.exe'))
$legacyDestination = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\FoxholeMultiboxer.V2.exe'))
$publish = Join-Path $PSScriptRoot 'publish'
$sdkVersions = & $dotnet --list-sdks
if (-not ($sdkVersions | Where-Object { $_ -match '^10\.' })) {
    throw 'The .NET 10 SDK is required. Install the SDK, then run this script again.'
}

foreach ($processName in @('FoxholeMultiboxer', 'FoxholeMultiboxer.V2')) {
    foreach ($process in (Get-Process $processName -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $destination -or $_.Path -eq $legacyDestination })) {
        if ($process.MainWindowHandle -ne 0) { $null = $process.CloseMainWindow() }
        if (!$process.WaitForExit(10000) -and ($process.Path -eq $destination -or $process.Path -eq $legacyDestination)) {
            Stop-Process -Id $process.Id -Force
            $process.WaitForExit()
        }
    }
}

& $dotnet restore $appProject --ignore-failed-sources -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }
& $dotnet restore $testProject --ignore-failed-sources -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Test project restore failed with exit code $LASTEXITCODE" }
& $dotnet test $testProject -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }
& $dotnet publish $appProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugSymbols=false -p:DebugType=None -p:NuGetAudit=false -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
$build = Get-Item -LiteralPath (Join-Path $publish 'FoxholeMultiboxer.exe')
Copy-Item -LiteralPath $build.FullName -Destination $destination -Force
if (Test-Path -LiteralPath $legacyDestination) { Remove-Item -LiteralPath $legacyDestination -Force }
$installed = Get-Item -LiteralPath $destination
if ($installed.Length -ne $build.Length -or $installed.LastWriteTimeUtc -ne $build.LastWriteTimeUtc) {
    throw 'The installed executable does not match the published build.'
}
$installed | Select-Object FullName, Length, LastWriteTime
Start-Process -FilePath $destination -WorkingDirectory (Split-Path -Parent $destination)
