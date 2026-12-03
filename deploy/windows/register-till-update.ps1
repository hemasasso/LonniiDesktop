# Registers "Lonnii Till Update" (run by lonnii.iss at every install): Lonnii.Updater as SYSTEM, started
# on demand by the app, which any signed-in Windows account may do - so a cashier's till installs updates
# without the administrator prompt. Lonnii.Updater only installs our own signed, newer installer
# (Lonnii.Shared.Security.TillUpdate), so letting anyone start it is safe.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File register-till-update.ps1 -Updater "C:\...\Lonnii.Updater.exe"
param([Parameter(Mandatory = $true)][string]$Updater)

$ErrorActionPreference = "Stop"
$name = "Lonnii Till Update"

# Allowed on battery, no other start condition, one hour at most (the installer takes a few minutes).
$action = New-ScheduledTaskAction -Execute $Updater
$principal = New-ScheduledTaskPrincipal -UserId "S-1-5-18" -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Hours 1) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Settings $settings `
    -Description "Installe les mises a jour de Lonnii Business sans demande d'autorisation" -Force | Out-Null

# Who may do what with the task: SYSTEM and administrators everything, every signed-in account
# (Authenticated Users) read and run it only. SIDs, so it works in any Windows language.
$service = New-Object -ComObject Schedule.Service
$service.Connect()
$service.GetFolder("\").GetTask($name).SetSecurityDescriptor("D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)", 0)
