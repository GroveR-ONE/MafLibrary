param(
  [int]$Hour = 2,
  [int]$Minute = 30,
  [int]$RetentionDays = 30,
  [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$taskName = 'MafLibrary daily data backup'
$root = Split-Path -Parent $PSScriptRoot
if ($Uninstall) {
  Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
  $legacySecrets = Join-Path $env:LOCALAPPDATA 'MafLibrary'
  foreach ($file in @('backup-pin.dpapi','backup-account.dpapi')) { $path = Join-Path $legacySecrets $file; if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force } }
  Write-Output 'Daily backup task removed. Existing backups were retained.'
  exit 0
}

if ($Hour -lt 0 -or $Hour -gt 23 -or $Minute -lt 0 -or $Minute -gt 59) { throw 'Hour must be 0–23 and Minute must be 0–59.' }
$backupScript = Join-Path $PSScriptRoot 'backup-data.ps1'
if (-not (Test-Path -LiteralPath $backupScript)) { throw "Backup script missing: $backupScript" }

$powerShell = Join-Path $PSHOME 'powershell.exe'
$arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$backupScript`" -RetentionDays $RetentionDays"
$action = New-ScheduledTaskAction -Execute $powerShell -Argument $arguments -WorkingDirectory $root
$trigger = New-ScheduledTaskTrigger -Daily -At ([datetime]::Today.AddHours($Hour).AddMinutes($Minute))
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 2) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description "Daily verified SQLite and uploads backup for MafLibrary." -Force | Out-Null
Write-Output "Installed '$taskName' at $('{0:D2}:{1:D2}' -f $Hour,$Minute), when this Windows user is logged on."
Write-Output "Backups: $(Join-Path $root 'backups\data-backups') (retention $RetentionDays days)."
Write-Output 'The library server must be running at the scheduled time. Backups are served only to loopback clients and require no account or PIN.'
