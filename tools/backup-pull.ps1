<#
.SYNOPSIS
  Copies Nazad's encrypted database backups from the production server to this PC (any folder: a local disk,
  an external drive, a network share, or your OneDrive / Google Drive folder, which then uploads them to the cloud).

.DESCRIPTION
  The server writes encrypted backups (.nzbk) into /opt/mypos/<env>/backups-offsite when Ayn -> Settings -> Backups
  has a "Folder" destination with the path /backups-offsite. This script fetches every file this PC does not have yet,
  over SSH with your key (the database stays closed to the internet), and deletes local copies older than -KeepDays.
  It uses Windows' built-in OpenSSH (ssh.exe / scp.exe). Nothing is decrypted here; use tools/backup-decrypt.py.

.EXAMPLE
  # One copy now, into OneDrive:
  powershell -ExecutionPolicy Bypass -File backup-pull.ps1 -Server 8.213.85.190 -Key "$env:USERPROFILE\.ssh\nazad_prod" -To "$env:OneDrive\Nazad backups"

.EXAMPLE
  # Run it every hour by itself (Windows Task Scheduler), keep 30 days:
  powershell -ExecutionPolicy Bypass -File backup-pull.ps1 -Server 8.213.85.190 -Key "$env:USERPROFILE\.ssh\nazad_prod" -To "D:\Nazad backups" -KeepDays 30 -Install -EveryMinutes 60
#>
param(
  [Parameter(Mandatory)] [string] $Server,
  [Parameter(Mandatory)] [string] $Key,
  [Parameter(Mandatory)] [string] $To,
  [string] $User = 'root',
  [string] $Env = 'production',
  [int] $KeepDays = 30,
  [switch] $Install,
  [int] $EveryMinutes = 60
)
$ErrorActionPreference = 'Stop'
$remote = "/opt/mypos/$Env/backups-offsite"
New-Item -ItemType Directory -Force -Path $To | Out-Null
$log = Join-Path $To 'backup-pull.log'
function Log($m) { $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $m"; Write-Host $line; Add-Content -Path $log -Value $line }

if ($Install) {
  $self = $MyInvocation.MyCommand.Path
  $argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$self`" -Server $Server -Key `"$Key`" -To `"$To`" -User $User -Env $Env -KeepDays $KeepDays"
  $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $argLine
  $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes $EveryMinutes)
  $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -DontStopOnIdleEnd -ExecutionTimeLimit (New-TimeSpan -Hours 2)
  Register-ScheduledTask -TaskName 'Nazad backup pull' -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
  Log "Scheduled 'Nazad backup pull' every $EveryMinutes min into $To (Task Scheduler). It runs while you are signed in."
}

$ssh = @('-i', $Key, '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=accept-new', '-o', 'ConnectTimeout=20')
# Finished files only (the server writes "<name>.part" and renames it when complete).
$list = & ssh.exe @ssh "$User@$Server" "cd $remote 2>/dev/null && find . -type f ! -name '*.part' -printf '%s %P\n'"
if ($LASTEXITCODE -ne 0) { Log "ERROR: could not reach $Server or $remote (exit $LASTEXITCODE). Check the key and that Ayn has a Folder destination /backups-offsite."; exit 1 }

$new = 0; $bytes = 0
foreach ($row in $list) {
  if (-not $row) { continue }
  $size, $rel = $row -split ' ', 2
  $local = Join-Path $To ($rel -replace '/', '\')
  if ((Test-Path $local) -and ((Get-Item $local).Length -eq [long]$size)) { continue }
  New-Item -ItemType Directory -Force -Path (Split-Path $local) | Out-Null
  & scp.exe @ssh -q "${User}@${Server}:$remote/$rel" "$local.part"
  if ($LASTEXITCODE -ne 0 -or (Get-Item "$local.part").Length -ne [long]$size) { Log "ERROR: copy failed for $rel"; Remove-Item "$local.part" -ErrorAction SilentlyContinue; continue }
  Move-Item -Force "$local.part" $local
  $new++; $bytes += [long]$size
}

$cut = (Get-Date).AddDays(-$KeepDays); $old = 0
Get-ChildItem -Path $To -Recurse -File | Where-Object { $_.Name -ne 'backup-pull.log' -and $_.LastWriteTime -lt $cut } | ForEach-Object { Remove-Item $_.FullName; $old++ }
Get-ChildItem -Path $To -Recurse -Directory | Sort-Object FullName -Descending | Where-Object { -not (Get-ChildItem $_.FullName -Force) } | Remove-Item

Log ("OK: {0} new file(s), {1:N1} MB; {2} older than {3} days removed. Folder: {4}" -f $new, ($bytes / 1MB), $old, $KeepDays, $To)
