using Beacon.Server.Data;

namespace Beacon.Server.Jobs;

/// <summary>Scripts that come with the server. Each line a sensor prints is one answer.</summary>
public sealed record BuiltIn(string Key, JobKind Kind, string Name, string Description, string Body, int TimeoutSeconds = 60, DevicePlatform Platform = DevicePlatform.Windows)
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
        .. Linux(),
    ];

    private static IEnumerable<BuiltIn> Linux()
    {
        BuiltIn Question(string key, string name, string description, string body) => new("linux-" + key, JobKind.Question, name, description, body, Platform: DevicePlatform.Linux);
        BuiltIn Action(string key, string name, string description, string body, int seconds = 60) => new("linux-" + key, JobKind.Action, name, description, body, seconds, DevicePlatform.Linux);
        return
        [
            Question("disk-space", "Free disk space", "Free space on each disk",
                """df -hlP -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs | awk 'NR > 1 { print $6 " " $4 " free of " $2 }'"""),
            Question("pending-restart", "Restart needed", "Whether updates are waiting for a restart",
                """
                if [ -f /run/reboot-required ] || [ -f /var/run/reboot-required ]; then echo Yes
                elif command -v needs-restarting >/dev/null; then needs-restarting -r >/dev/null 2>&1 && echo No || echo Yes
                elif [ -d "/lib/modules/$(uname -r)" ] || [ -f /run/systemd/container ]; then echo No
                else echo 'Yes, for a new kernel'; fi
                """),
            Question("uptime", "Days since last restart", "Full days since the system started", """awk '{ print int($1 / 86400) " days" }' /proc/uptime"""),
            Question("version", "Distribution and kernel", "Name, version and running kernel", """. /etc/os-release; echo "$PRETTY_NAME, kernel $(uname -r)" """.Trim()),
            Question("updates", "Available updates", "Number of packages that could be updated, from the system's last check",
                """
                if command -v apt-get >/dev/null; then
                  if ls /var/lib/apt/lists/*_Packages* >/dev/null 2>&1; then apt-get -s -o Debug::NoLocking=true dist-upgrade | grep -c '^Inst' || true
                  else echo 'Unknown, refresh the package lists first'; fi
                elif command -v dnf >/dev/null; then
                  list=$(dnf -q -C check-update 2>/dev/null)
                  case $? in
                    0) echo 0 ;;
                    100) echo "$list" | awk '/^Obsoleting/ { exit } NF == 3 { n++ } END { print n + 0 }' ;;
                    *) echo 'Unknown, refresh the package lists first' ;;
                  esac
                elif command -v checkupdates >/dev/null; then checkupdates 2>/dev/null | wc -l
                else echo Unknown; fi
                """),
            Question("signed-in", "Signed-in people", "Who has an open session", """who | awk '{ print $1 }' | sort -u | grep . || echo Nobody"""),
            Question("admins", "Accounts with sudo", "Members of the sudo and wheel groups", """getent group sudo wheel | cut -d: -f4 | tr , '\n' | sort -u | grep . || echo None"""),
            Question("processes", "Running programs", "Names of all running processes", "ps -eo comm= | grep -v '^kworker' | sort -u"),
            Question("failed-services", "Failed services", "Services that systemd reports as failed", """systemctl list-units --failed --plain --no-legend | awk '{ print $1 }' | grep . || echo None"""),
            Question("ports", "Open ports", "Ports on which programs accept connections from the network",
                """ss -Hltn | awk '{ print $4 }' | grep -v -e '^127\.' -e '^\[::1\]' | sed 's/.*://' | sort -nu | grep . || echo None"""),
            Question("firewall", "Firewall", "Whether ufw, firewalld or nftables is active",
                """
                if command -v ufw >/dev/null && ufw status | grep -q '^Status: active'; then echo 'On (ufw)'
                elif systemctl is-active --quiet firewalld; then echo 'On (firewalld)'
                # Rules that let everything in are not a firewall, and Debian has such rules by default.
                elif command -v nft >/dev/null && nft list ruleset 2>/dev/null | awk '/chain /{ i = 0 } /hook input/{ i = 1; if (/policy drop/) on = 1 } i && /^[ \t]*(counter [a-z0-9 ]*)?(drop|reject)/{ on = 1 } END { exit !on }'; then echo 'On (nftables)'
                else echo Off; fi
                """),
            Question("root-login", "SSH sign-in as root", "The setting of the SSH server",
                """if command -v sshd >/dev/null || [ -x /usr/sbin/sshd ]; then PATH=$PATH:/usr/sbin sshd -T 2>/dev/null | awk '$1 == "permitrootlogin" { print $2; found = 1 } END { if (!found) print "Unknown" }'; else echo 'No SSH server'; fi"""),

            Action("refresh-packages", "Refresh the package lists", "Asks the system's package sources what is new. Installs nothing",
                """
                if command -v apt-get >/dev/null; then apt-get update
                elif command -v dnf >/dev/null; then dnf makecache
                elif command -v zypper >/dev/null; then zypper --non-interactive refresh
                else echo 'No known package manager.' >&2; exit 1; fi
                """, 600),
            Action("clean-packages", "Clean the package cache", "Deletes downloaded package files to free disk space",
                """
                if command -v apt-get >/dev/null; then apt-get clean
                elif command -v dnf >/dev/null; then dnf clean packages
                elif command -v zypper >/dev/null; then zypper --non-interactive clean
                else echo 'No known package manager.' >&2; exit 1; fi && df -h /var
                """, 300),
            Action("trim-journal", "Trim the system log", "Keeps the newest 200 MB of the journal", "journalctl --vacuum-size=200M", 300),
            Action("restart", "Restart in 5 minutes", "Warns people in a terminal, then restarts. Unsaved work is lost", """shutdown -r +5 "Your administrator scheduled a restart in 5 minutes. Please save your work." """.Trim()),
            Action("cancel-restart", "Cancel a planned restart", "Stops a restart that is still counting down", "shutdown -c && echo 'No restart is planned.'"),
        ];
    }
}
