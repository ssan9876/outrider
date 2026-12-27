using Beacon.Server.Data;

namespace Beacon.Server.Jobs;

/// <summary>Scripts that come with the server. Each line a sensor prints is one answer.</summary>
public sealed record BuiltIn(string Key, JobKind Kind, string Name, string Description, string Body, int TimeoutSeconds = 60)
{
    public static readonly IReadOnlyList<BuiltIn> All =
    [
        new("disk-space", JobKind.Question, "Free disk space", "Free space on each fixed disk",
            """Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { '{0} {1:N0} GB free of {2:N0} GB' -f $_.DeviceID, ($_.FreeSpace / 1GB), ($_.Size / 1GB) }"""),
        new("pending-restart", JobKind.Question, "Restart needed", "Whether Windows is waiting for a restart",
            """
            $session = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue
            if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { 'Yes, for Windows Update' }
            elseif (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { 'Yes, for a Windows component' }
            elseif ($session.PendingFileRenameOperations) { 'Yes, to replace files in use' }
            else { 'No' }
            """),
        new("uptime", JobKind.Question, "Days since last restart", "Full days since Windows started",
            """'{0} days' -f [math]::Floor(((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalDays)"""),
        new("windows-version", JobKind.Question, "Windows version and build", "Edition, version and exact build",
            """
            $v = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
            '{0} {1} (build {2}.{3})' -f (Get-CimInstance Win32_OperatingSystem).Caption.Replace('Microsoft ', ''), $v.DisplayVersion, $v.CurrentBuildNumber, $v.UBR
            """),
        new("last-update", JobKind.Question, "Newest installed update", "The most recent Windows update and its date",
            """
            $u = Get-HotFix | Where-Object InstalledOn | Sort-Object InstalledOn -Descending | Select-Object -First 1
            if ($u) { '{0} on {1:yyyy-MM-dd}' -f $u.HotFixID, $u.InstalledOn } else { 'None recorded' }
            """),
        new("signed-in-user", JobKind.Question, "Signed-in user", "Who is using the PC's own screen and keyboard",
            """$u = (Get-CimInstance Win32_ComputerSystem).UserName; if ($u) { $u } else { 'Nobody' }"""),
        new("local-admins", JobKind.Question, "Local administrators", "Members of the local Administrators group",
            """
            $group = ([Security.Principal.SecurityIdentifier]'S-1-5-32-544').Translate([Security.Principal.NTAccount]).Value.Split('\')[1]
            ([ADSI]"WinNT://$env:COMPUTERNAME/$group,group").psbase.Invoke('Members') | ForEach-Object {
                $path = ([ADSI]$_).Path -replace '^WinNT://', '' -replace '/', '\'
                $path -replace "^.*\\$([regex]::Escape($env:COMPUTERNAME))\\", '(this PC)\'
            }
            """),
        new("processes", JobKind.Question, "Running programs", "Names of all running processes",
            """Get-Process | Select-Object -ExpandProperty ProcessName | Sort-Object -Unique"""),
        new("stopped-services", JobKind.Question, "Stopped automatic services", "Services that should be running but are not",
            """
            $s = Get-CimInstance Win32_Service -Filter "StartMode='Auto' AND State<>'Running'" | Where-Object {
                -not (Test-Path "HKLM:\SYSTEM\CurrentControlSet\Services\$($_.Name)\TriggerInfo") -and -not $_.DelayedAutoStart -and $_.ExitCode -ne 0 }
            if ($s) { $s | ForEach-Object { '{0} ({1})' -f $_.DisplayName, $_.Name } } else { 'None' }
            """),
        new("defender", JobKind.Question, "Microsoft Defender status", "Real-time protection and age of the definitions",
            """
            $d = $null
            try { $d = Get-MpComputerStatus -ErrorAction Stop } catch { }
            if (-not $d) { 'Not available' }
            elseif (-not $d.RealTimeProtectionEnabled) { 'Real-time protection is off' }
            elseif ($d.AntivirusSignatureAge -gt 7) { 'On, definitions older than 7 days' }
            else { 'On and up to date' }
            """),
        new("firewall", JobKind.Question, "Windows Firewall", "Network profiles where the firewall is off",
            """
            $off = Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { "$($_.Enabled)" -ne 'True' }
            if ($off) { $off | ForEach-Object { 'Off for {0} networks' -f $_.Name.ToLower() } } else { 'On' }
            """),
        new("bitlocker", JobKind.Question, "BitLocker on the system drive", "Whether the Windows drive is encrypted",
            """
            $v = $null
            try { $v = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction Stop } catch { }
            if (-not $v) { 'Not available' } elseif ($v.ProtectionStatus -eq 'On') { 'Protected' } else { 'Not protected ({0})' -f $v.VolumeStatus }
            """),

        new("group-policy", JobKind.Action, "Refresh Group Policy", "Applies changed computer policies now",
            """
            gpupdate.exe /target:computer /wait:300
            exit $LASTEXITCODE
            """, 600),
        new("flush-dns", JobKind.Action, "Clear the DNS cache", "Makes Windows look up names again",
            """
            Clear-DnsClientCache -ErrorAction Stop
            'The DNS cache was cleared.'
            """),
        new("print-queue", JobKind.Action, "Clear stuck print jobs", "Deletes all waiting print jobs and restarts the print service",
            """
            $ErrorActionPreference = 'Stop'
            Stop-Service Spooler -Force
            try { Get-ChildItem "$env:SystemRoot\System32\spool\PRINTERS" -File | Remove-Item -Force }
            finally { Start-Service Spooler }
            'The print queue is empty.'
            """, 120),
        new("restart", JobKind.Action, "Restart in 5 minutes", "Warns the signed-in user, then restarts. Unsaved work is lost",
            """
            shutdown.exe /r /t 300 /c "Your administrator scheduled a restart in 5 minutes. Please save your work."
            exit $LASTEXITCODE
            """),
        new("cancel-restart", JobKind.Action, "Cancel a planned restart", "Stops a restart that is still counting down",
            """
            shutdown.exe /a
            exit $LASTEXITCODE
            """),
    ];
}
