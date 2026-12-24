# Checks the two things that need administrator rights: files open in other programs, and owners.
# Works only in a new folder of its own under TEMP, and removes it at the end. Changes no settings.
# Asks for administrator rights by itself:
#   powershell -ExecutionPolicy Bypass -File tools\admin-check.ps1 -Exe path\to\dubdeck-cli.exe
param([Parameter(Mandatory)][string]$Exe)
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')) {
    # Windows asks for a yes; the check then runs in a window of its own, which stays open.
    Start-Process powershell -Verb RunAs -ArgumentList '-NoExit', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Exe', "`"$((Resolve-Path $Exe).Path)`""
    'The check runs in the new window.'; exit
}
$log = Join-Path $env:TEMP 'dubdeck-admin-check.txt'; Start-Transcript $log -Force | Out-Null
$root = Join-Path $env:TEMP ("dubdeck-admin-check-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$src = "$root\src"; $dst = "$root\dst"; $env:DUBDECK_DATADIR = "$root\data"
New-Item -ItemType Directory $src | Out-Null
function Say($name, $ok) { if ($ok) { "OK    $name" } else { "WRONG $name" } }
$before = @(Get-CimInstance Win32_ShadowCopy).Count
try {
    $bytes = New-Object byte[] 3000000; (New-Object Random 5).NextBytes($bytes)
    [IO.File]::WriteAllBytes("$src\open.dat", $bytes); 'x' | Out-File "$src\owned.txt"
    $sum = (Get-FileHash "$src\open.dat").Hash
    $acl = Get-Acl "$src\owned.txt"; $acl.SetOwner([Security.Principal.SecurityIdentifier]'S-1-5-18'); Set-Acl "$src\owned.txt" $acl
    $hold = [IO.File]::Open("$src\open.dat", 'Open', 'ReadWrite', 'None')
    try { & $Exe $src $dst --owner | Select-Object -Last 6 } finally { $hold.Close() }
    Say 'open file copied, same content' ((Test-Path "$dst\open.dat") -and (Get-FileHash "$dst\open.dat").Hash -eq $sum)
    Say 'owner copied' ((Get-Acl "$dst\owned.txt").GetOwner([Security.Principal.SecurityIdentifier]).Value -eq 'S-1-5-18')
    Say 'shadow copy removed again' (@(Get-CimInstance Win32_ShadowCopy).Count -eq $before)
}
finally { Remove-Item -Recurse -Force $root; Stop-Transcript | Out-Null; "Saved in $log" }
