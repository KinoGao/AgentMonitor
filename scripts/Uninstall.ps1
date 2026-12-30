param([switch]$Elevated)
$ErrorActionPreference = 'Stop'
$installRoot = 'D:\AgentMonitor'
$taskTemporary = 'D:\tmp\agentmonitor-uninstall-' + [guid]::NewGuid().ToString('N')
New-Item -ItemType Directory -Path $taskTemporary -Force | Out-Null
foreach ($name in @('TEMP','TMP','TMPDIR')) { [Environment]::SetEnvironmentVariable($name,$taskTemporary,'Process') }
try {
    $administrator = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $administrator) {
        if ($Elevated) { throw 'Administrator authorization was not granted.' }
        $process = Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"' + $PSCommandPath + '"'),'-Elevated') -WindowStyle Hidden -PassThru
        $process.WaitForExit(); if ($process.ExitCode -ne 0) { throw 'Uninstall did not complete.' }; return
    }
    $manifestPath = Join-Path $installRoot 'installed.json'
    if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'No AgentMonitor installation manifest found.' }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.product -ne 'AgentMonitor') { throw 'Installation identity did not match.' }
    $collector = Join-Path $installRoot 'app\collector\AgentMonitor.Collector.exe'
    if (Test-Path -LiteralPath $collector) { & $collector --command shutdown | Out-Null }
    $task = Get-ScheduledTask -TaskName 'AgentMonitor-Collector' -ErrorAction SilentlyContinue
    if ($task) {
        $deadline=(Get-Date).AddSeconds(10)
        while ((Get-ScheduledTask -TaskName 'AgentMonitor-Collector').State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
        Stop-ScheduledTask -TaskName 'AgentMonitor-Collector' -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName 'AgentMonitor-Collector' -Confirm:$false
    }
    foreach ($directory in @($manifest.shortcutDirectory, $manifest.programsDirectory) | Select-Object -Unique) {
        if (-not $directory) { continue }
        $shortcut = Join-Path $directory 'AgentMonitor.lnk'
        if (Test-Path -LiteralPath $shortcut) {
            $shell = New-Object -ComObject WScript.Shell
            $allowedTargets = @((Join-Path $installRoot 'AgentMonitor.exe'), (Join-Path $installRoot 'app\desktop\AgentMonitor.exe'))
            if ($shell.CreateShortcut($shortcut).TargetPath -in $allowedTargets) { Remove-Item -LiteralPath $shortcut -Force }
        }
    }
    $manifest | Add-Member -NotePropertyName uninstalledAt -NotePropertyValue ([DateTimeOffset]::Now.ToString('O')) -Force
    $manifest | ConvertTo-Json | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    Write-Host 'Autostart was removed and collection stopped. D:\AgentMonitor and project sources were preserved.'
} finally {
    if (Test-Path -LiteralPath $taskTemporary) {
        $resolved=(Resolve-Path -LiteralPath $taskTemporary).Path
        if ($resolved.StartsWith('D:\tmp\agentmonitor-uninstall-', [StringComparison]::OrdinalIgnoreCase)) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    }
}
