param([switch]$Elevated, [string]$ControlUserSid, [string]$ShortcutDirectory, [string]$ProgramsDirectory, [switch]$NoLaunch, [switch]$DesktopOnly)
$ErrorActionPreference = 'Stop'
$installRoot = 'D:\AgentMonitor'
$taskName = 'AgentMonitor-Collector'
$releaseVersion = '1.1.0'
$taskTemporary = 'D:\tmp\agentmonitor-install-' + [guid]::NewGuid().ToString('N')
New-Item -ItemType Directory -Path $taskTemporary -Force | Out-Null
foreach ($name in @('TEMP','TMP','TMPDIR')) { [Environment]::SetEnvironmentVariable($name,$taskTemporary,'Process') }
if (-not $ControlUserSid) { $ControlUserSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
if (-not $ShortcutDirectory) { $ShortcutDirectory = [Environment]::GetFolderPath('Desktop') }
if (-not $ProgramsDirectory) { $ProgramsDirectory = [Environment]::GetFolderPath('Programs') }
function Save-AgentMonitorShortcuts {
    foreach ($directory in @($ShortcutDirectory, $ProgramsDirectory) | Select-Object -Unique) {
        if (-not $directory) { continue }
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut((Join-Path $directory 'AgentMonitor.lnk'))
        $shortcut.TargetPath = Join-Path $installRoot 'AgentMonitor.exe'
        $shortcut.WorkingDirectory = $installRoot
        $shortcut.IconLocation = (Join-Path $installRoot 'app\desktop\AgentMonitor.exe') + ',0'
        $shortcut.Description = 'AgentMonitor - local C-volume activity'
        $shortcut.Save()
    }
}
function Update-AgentMonitorRetention {
    param($Settings, [string]$PreviousVersion)
    $previousRelease = $null
    if ([version]::TryParse($PreviousVersion, [ref]$previousRelease) -and
        $previousRelease -lt [version]'1.1.0' -and [int]$Settings.retentionDays -eq 7) {
        $Settings.retentionDays = 30
    }
}
$isAdministrator = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
try {
    if (-not $isAdministrator) {
        if ($Elevated) { throw 'Administrator authorization was not granted.' }
        $arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"' + $PSCommandPath + '"'),'-Elevated','-ControlUserSid',$ControlUserSid,'-ShortcutDirectory',('"' + $ShortcutDirectory + '"'),'-ProgramsDirectory',('"' + $ProgramsDirectory + '"'),'-NoLaunch')
        if ($DesktopOnly) { $arguments += '-DesktopOnly' }
        Write-Host 'Windows will ask for administrator authorization to update D:\AgentMonitor.'
        $installer = Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $arguments -WindowStyle Hidden -PassThru
        $installer.WaitForExit()
        if ($installer.ExitCode -ne 0) {
            $errorLog = Join-Path $installRoot 'logs\install-error.log'
            $reason = if (Test-Path -LiteralPath $errorLog) { Get-Content -LiteralPath $errorLog -Raw -Encoding UTF8 } else { 'Windows authorization or installation failed.' }
            throw ("Installation did not complete (exit $($installer.ExitCode)). " + $reason)
        }
        if (-not $NoLaunch) { Start-Process -FilePath (Join-Path $installRoot 'app\desktop\AgentMonitor.exe') -WorkingDirectory (Join-Path $installRoot 'app\desktop') }
        Write-Host "Installed: $installRoot"
        return
    }
    $sourceRoot = $PSScriptRoot
    if (-not (Test-Path -LiteralPath (Join-Path $sourceRoot 'collector\AgentMonitor.Collector.exe')) -or -not (Test-Path -LiteralPath (Join-Path $sourceRoot 'AgentMonitor.exe'))) { throw 'Extract the complete release and open AgentMonitor.exe.' }
    if ($DesktopOnly) {
        $manifestPath = Join-Path $installRoot 'installed.json'
        if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'AgentMonitor is not installed. Open AgentMonitor.exe from the release first.' }
        $existingManifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($existingManifest.product -ne 'AgentMonitor') { throw 'Unexpected installation manifest.' }
        $existingRelease = $null
        if (-not [version]::TryParse([string]$existingManifest.version, [ref]$existingRelease) -or $existingRelease -lt [version]'1.1.0') {
            throw 'Version 1.1 requires the matching collector. Open the release AgentMonitor.exe to perform a full update.'
        }
        $desktopSource = Join-Path $sourceRoot 'desktop'
        $desktopTarget = Join-Path $installRoot 'app\desktop'
        foreach ($directory in @($installRoot,(Join-Path $installRoot 'app'),$desktopTarget,$desktopSource)) {
            $item = Get-Item -LiteralPath $directory -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('Refusing a reparse point: ' + $directory) }
        }
        $desktopExe = Join-Path $desktopTarget 'AgentMonitor.exe'
        $openDesktop = Get-Process -Name AgentMonitor -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $desktopExe }
        if ($openDesktop) { throw 'Close the installed AgentMonitor window before updating its desktop files.' }
        $sourceFiles = @(Get-ChildItem -LiteralPath $desktopSource -Recurse -File)
        if (-not ($sourceFiles | Where-Object { $_.Name -eq 'AgentMonitor.exe' })) { throw 'The desktop distribution is incomplete.' }
        foreach ($entry in (Get-ChildItem -LiteralPath $desktopTarget,$desktopSource -Recurse -Force)) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('Unexpected reparse point: ' + $entry.FullName) }
        }
        $backup = Join-Path $taskTemporary 'desktop-backup'
        Copy-Item -LiteralPath $desktopTarget -Destination $backup -Recurse
        try {
            foreach ($entry in (Get-ChildItem -LiteralPath $desktopSource -Force)) { Copy-Item -LiteralPath $entry.FullName -Destination $desktopTarget -Recurse -Force }
            foreach ($file in $sourceFiles) {
                $relative = $file.FullName.Substring($desktopSource.Length + 1)
                if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $desktopTarget $relative) -Algorithm SHA256).Hash) { throw ('Desktop verification failed: ' + $relative) }
            }
        } catch {
            foreach ($entry in (Get-ChildItem -LiteralPath $backup -Force)) { Copy-Item -LiteralPath $entry.FullName -Destination $desktopTarget -Recurse -Force }
            throw
        }
        $licenseSource = Join-Path $sourceRoot 'licenses'
        if (Test-Path -LiteralPath $licenseSource) { Copy-Item -LiteralPath $licenseSource -Destination (Join-Path $installRoot 'app') -Recurse -Force }
        foreach ($file in @('README.md','LICENSE','THIRD-PARTY-NOTICES.md')) {
            $from = Join-Path $sourceRoot $file
            if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination $installRoot -Force }
        }
        $readmeAssets = Join-Path $sourceRoot 'assets'
        if (Test-Path -LiteralPath $readmeAssets) { Copy-Item -LiteralPath $readmeAssets -Destination $installRoot -Recurse -Force }
        Copy-Item -LiteralPath (Join-Path $sourceRoot 'AgentMonitor.exe') -Destination $installRoot -Force
        Save-AgentMonitorShortcuts
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $manifest | Add-Member -NotePropertyName programsDirectory -NotePropertyValue $ProgramsDirectory -Force
        $manifest | Add-Member -NotePropertyName shortcutDirectory -NotePropertyValue $ShortcutDirectory -Force
        $manifest | Add-Member -NotePropertyName desktopVersion -NotePropertyValue $releaseVersion -Force
        $manifest | ConvertTo-Json | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        Write-Host ('Desktop updated and verified: ' + $desktopTarget + '. Collector state was preserved.')
        return
    }
    if ((Get-Volume -DriveLetter D).FileSystem -ne 'NTFS') { throw 'D: must use NTFS for local access controls.' }
    $desktopExe = Join-Path $installRoot 'app\desktop\AgentMonitor.exe'
    if (Get-Process -Name AgentMonitor -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $desktopExe }) {
        throw 'Close the AgentMonitor window before updating. The collector and records have not been changed.'
    }
    $userSid = [Security.Principal.SecurityIdentifier]::new($ControlUserSid)
    $userAccount = $userSid.Translate([Security.Principal.NTAccount]).Value
    if (Test-Path -LiteralPath $installRoot) {
        $existing = Get-Item -LiteralPath $installRoot -Force
        if ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The installation directory cannot be a reparse point.' }
        if ((Get-ChildItem -LiteralPath $installRoot -Force | Measure-Object).Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $installRoot 'installed.json'))) { throw 'The installation directory contains unrelated files.' }
    }
    foreach ($subdirectory in @('','app','config','data','logs')) {
        $target = if ($subdirectory) { Join-Path $installRoot $subdirectory } else { $installRoot }
        if (Test-Path -LiteralPath $target) { if ((Get-Item -LiteralPath $target -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing a reparse point: $target" } }
        New-Item -ItemType Directory -Path $target -Force | Out-Null
    }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    $propagate = [Security.AccessControl.PropagationFlags]::None
    foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl',$inherit,$propagate,'Allow'))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($userSid,'ReadAndExecute',$inherit,$propagate,'Allow'))
    Set-Acl -LiteralPath $installRoot -AclObject $acl
    $oldTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($oldTask) {
        $oldCollector = Join-Path $installRoot 'app\collector\AgentMonitor.Collector.exe'
        if (Test-Path -LiteralPath $oldCollector) { & $oldCollector --command shutdown | Out-Null }
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-ScheduledTask -TaskName $taskName).State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
        Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    }
    $previousVersion = ''
    $previousManifestPath = Join-Path $installRoot 'installed.json'
    if (Test-Path -LiteralPath $previousManifestPath) {
        $previousVersion = [string](Get-Content -LiteralPath $previousManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json).version
    }
    $manifest = @{ product='AgentMonitor'; version=$releaseVersion; installedAt=[DateTimeOffset]::Now.ToString('O'); userSid=$ControlUserSid; shortcutDirectory=$ShortcutDirectory; programsDirectory=$ProgramsDirectory }
    foreach ($folder in @('collector','desktop','licenses')) {
        $from = Join-Path $sourceRoot $folder
        if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination (Join-Path $installRoot 'app') -Recurse -Force }
    }
    foreach ($file in @('AgentMonitor.exe','README.md','LICENSE','THIRD-PARTY-NOTICES.md','Uninstall.ps1','Uninstall.cmd','Start.cmd','SHA256SUMS.txt')) {
        $from = Join-Path $sourceRoot $file
        if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination $installRoot -Force }
    }
    $readmeAssets = Join-Path $sourceRoot 'assets'
    if (Test-Path -LiteralPath $readmeAssets) { Copy-Item -LiteralPath $readmeAssets -Destination $installRoot -Recurse -Force }
    $configuration = Join-Path $installRoot 'config\settings.json'
    if (Test-Path -LiteralPath $configuration) {
        $settings = Get-Content -LiteralPath $configuration -Raw -Encoding UTF8 | ConvertFrom-Json
        $settings.controlUserSid = $ControlUserSid
        Update-AgentMonitorRetention -Settings $settings -PreviousVersion $previousVersion
    } else {
        $settings = @{ retentionDays=30; maxStorageMb=2048; desiredState='Running'; controlUserSid=$ControlUserSid; agents=@(
            @{id='codex';name='Codex';enabled=$true;executablePatterns=@('C:\Program Files\WindowsApps\OpenAI.Codex_*\app\ChatGPT.exe','C:\Users\*\AppData\Local\OpenAI\Codex\bin\*\codex.exe')},
            @{id='deepseek-harness';name='DeepSeek Harness';enabled=$true;executablePatterns=@('D:\AI_Agent\DeepSeek Harness\DeepSeek Harness.exe')}
        ) }
    }
    $settings | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $configuration -Encoding UTF8
    foreach ($child in (Get-ChildItem -LiteralPath $installRoot -Recurse -Force)) {
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('Unexpected reparse point: ' + $child.FullName) }
        $childAcl = Get-Acl -LiteralPath $child.FullName
        foreach ($explicitRule in @($childAcl.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]))) { $childAcl.RemoveAccessRuleSpecific($explicitRule) }
        $childAcl.SetAccessRuleProtection($false,$false)
        Set-Acl -LiteralPath $child.FullName -AclObject $childAcl
    }
    $executable = Join-Path $installRoot 'app\collector\AgentMonitor.Collector.exe'
    $action = New-ScheduledTaskAction -Execute $executable -Argument ('--root "' + $installRoot + '"') -WorkingDirectory (Split-Path -Parent $executable)
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $userAccount
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $options = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1)) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $options -Description 'Local C-volume Agent file activity collector. Program and data are stored on D:.' -Force | Out-Null
    Start-ScheduledTask -TaskName $taskName
    $deadline = (Get-Date).AddSeconds(20)
    $responded = $false
    while ((Get-Date) -lt $deadline) {
        $result = & $executable --command status 2>$null
        if ($LASTEXITCODE -eq 0) { $status = ($result | Out-String | ConvertFrom-Json).status; $responded=$true; break }
        Start-Sleep -Milliseconds 300
    }
    if (-not $responded) { throw 'The collector did not respond. Check D:\AgentMonitor\logs\collector.log.' }
    if ($status.state -eq 'Faulted') { throw ('Collector startup failed: ' + $status.detail) }
    Save-AgentMonitorShortcuts
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installRoot 'installed.json') -Encoding UTF8
    Write-Host "Installed and verified: $installRoot ($($status.state))"
} catch {
    if ($isAdministrator -and (Test-Path -LiteralPath (Join-Path $installRoot 'logs'))) { $_ | Out-String | Set-Content -LiteralPath (Join-Path $installRoot 'logs\install-error.log') -Encoding UTF8 }
    Write-Error $_
    exit 1
} finally {
    if (Test-Path -LiteralPath $taskTemporary) {
        $resolved = (Resolve-Path -LiteralPath $taskTemporary).Path
        if ($resolved.StartsWith('D:\tmp\agentmonitor-install-', [StringComparison]::OrdinalIgnoreCase)) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    }
}
