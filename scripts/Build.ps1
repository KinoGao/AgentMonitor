param(
    [string]$DotnetPath,
    [string]$BuildRoot,
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$ownsTemporary = [string]::IsNullOrWhiteSpace($BuildRoot)
if ($ownsTemporary) { $BuildRoot = 'D:\tmp\agentmonitor-build-' + [guid]::NewGuid().ToString('N') }
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
if (-not $BuildRoot.StartsWith('D:\tmp\', [StringComparison]::OrdinalIgnoreCase)) { throw 'BuildRoot must be a task directory below D:\tmp.' }
New-Item -ItemType Directory -Path $BuildRoot -Force | Out-Null
$buildTemporary = Join-Path $BuildRoot 'temp'
New-Item -ItemType Directory -Path $buildTemporary -Force | Out-Null
foreach ($name in @('TEMP', 'TMP', 'TMPDIR')) { [Environment]::SetEnvironmentVariable($name, $buildTemporary, 'Process') }
$env:AGENTMONITOR_BUILD_ROOT = $BuildRoot
$env:DOTNET_CLI_HOME = Join-Path $BuildRoot 'cli'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:NUGET_PACKAGES = Join-Path $BuildRoot 'packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $BuildRoot 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $BuildRoot 'nuget-plugins'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
function Invoke-Dotnet {
    & $script:DotnetPath @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet command failed with exit code $LASTEXITCODE" }
}
try {
    if (-not $DotnetPath) {
        $available = Get-Command dotnet.exe -ErrorAction SilentlyContinue
        if ($available) { $DotnetPath = $available.Source }
    }
    if (-not $DotnetPath) {
        Write-Host 'Downloading the official .NET 10 SDK to the task temporary directory...'
        $metadata = Join-Path $BuildRoot 'releases.json'
        & curl.exe -fsSL --retry 3 --connect-timeout 15 --max-time 90 -o $metadata 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
        if ($LASTEXITCODE -ne 0) { throw 'SDK metadata download failed.' }
        $release = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
        $sdk = $release.releases[0].sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.zip' } | Select-Object -First 1
        $archive = Join-Path $BuildRoot 'sdk.zip'
        & curl.exe -fsSL --retry 3 --connect-timeout 15 --max-time 1800 -o $archive $sdk.url
        if ($LASTEXITCODE -ne 0) { throw 'SDK download failed.' }
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash -ne $sdk.hash) { throw 'SDK SHA512 verification failed.' }
        $sdkDirectory = Join-Path $BuildRoot 'sdk'
        Expand-Archive -LiteralPath $archive -DestinationPath $sdkDirectory
        $DotnetPath = Join-Path $sdkDirectory 'dotnet.exe'
    }
    $DotnetPath = (Resolve-Path -LiteralPath $DotnetPath).Path
    $env:DOTNET_ROOT = Split-Path -Parent $DotnetPath
    Push-Location $projectRoot
    try {
        Invoke-Dotnet build 'AgentMonitor.slnx' -c Release --nologo -v minimal --disable-build-servers
        Invoke-Dotnet (Join-Path $BuildRoot 'bin\AgentMonitor.Tests\Release\net10.0-windows\AgentMonitor.Tests.dll')
        if (-not $SkipPublish) {
            $distribution = Join-Path $projectRoot 'dist\AgentMonitor'
            Invoke-Dotnet publish 'src\AgentMonitor.Collector\AgentMonitor.Collector.csproj' -c Release -r win-x64 --self-contained true -o (Join-Path $distribution 'collector') --nologo -v minimal --disable-build-servers -p:DebugType=None -p:DebugSymbols=false
            Invoke-Dotnet publish 'src\AgentMonitor.Desktop\AgentMonitor.Desktop.csproj' -c Release -r win-x64 --self-contained true -o (Join-Path $distribution 'desktop') --nologo -v minimal --disable-build-servers -p:DebugType=None -p:DebugSymbols=false
            & (Join-Path $PSScriptRoot 'Build-Launcher.ps1') -OutputDirectory $distribution
            foreach ($file in @('Install.ps1','Uninstall.ps1','Install.cmd','Uninstall.cmd','Start.cmd')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $distribution -Force }
            foreach ($file in @('README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md')) { Copy-Item -LiteralPath (Join-Path $projectRoot $file) -Destination $distribution -Force }
            $readmeAssets = Join-Path $distribution 'assets'
            New-Item -ItemType Directory -Path $readmeAssets -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $projectRoot 'assets\website-preview.png') -Destination $readmeAssets -Force
            $licenseDirectory = Join-Path $distribution 'licenses'
            New-Item -ItemType Directory -Path $licenseDirectory -Force | Out-Null
            Get-ChildItem -LiteralPath (Join-Path $projectRoot 'third-party') -File | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $licenseDirectory -Force }
            $sdkNotices = Join-Path $env:DOTNET_ROOT 'ThirdPartyNotices.txt'
            if (Test-Path -LiteralPath $sdkNotices) { Copy-Item -LiteralPath $sdkNotices -Destination (Join-Path $licenseDirectory 'dotnet-ThirdPartyNotices.txt') -Force }
            Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Recurse -File | Where-Object { $_.Name -match '^(LICENSE|NOTICE|THIRD.?PARTY)' } | ForEach-Object {
                $relative = $_.FullName.Substring($env:NUGET_PACKAGES.Length + 1).Replace('\','_')
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $licenseDirectory $relative) -Force
            }
            $hashes = Get-ChildItem -LiteralPath $distribution -Recurse -File | Where-Object {$_.Name -ne 'SHA256SUMS.txt'} | ForEach-Object {
                '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash, $_.FullName.Substring($distribution.Length + 1)
            }
            $hashes | Set-Content -LiteralPath (Join-Path $distribution 'SHA256SUMS.txt') -Encoding UTF8
            Write-Host "Ready: $distribution"
        }
    } finally { Pop-Location }
} finally {
    if ($ownsTemporary -and (Test-Path -LiteralPath $BuildRoot)) {
        $resolved = (Resolve-Path -LiteralPath $BuildRoot).Path
        if (-not $resolved.StartsWith('D:\tmp\agentmonitor-build-', [StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing unsafe temporary cleanup.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
