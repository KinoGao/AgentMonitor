param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'The Windows .NET Framework C# compiler is required to build the launcher.' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /warn:4 /warnaserror+ `
    ('/out:' + (Join-Path $OutputDirectory 'AgentMonitor.exe')) `
    ('/win32manifest:' + (Join-Path $projectRoot 'src\AgentMonitor.Desktop\app.manifest')) `
    ('/win32icon:' + (Join-Path $projectRoot 'src\AgentMonitor.Desktop\Assets\AgentMonitor.ico')) `
    /reference:System.Windows.Forms.dll /reference:System.Runtime.Serialization.dll `
    (Join-Path $projectRoot 'src\AgentMonitor.Launcher\LauncherPolicy.cs') `
    (Join-Path $projectRoot 'src\AgentMonitor.Launcher\Program.cs')
if ($LASTEXITCODE -ne 0) { throw "Launcher compilation failed with exit code $LASTEXITCODE." }
