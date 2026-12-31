# Outrider guide

How to install, use and look after Outrider. For an overview, see the [README](../README.md).

- [Install the server](#install-the-server)
- [Sign-in and roles](#sign-in-and-roles)
- [Add PCs](#add-pcs)
- [Questions, actions and groups](#questions-actions-and-groups)
- [Software](#software)
- [Patching](#patching)
- [Self-service portal](#self-service-portal)
- [Alerts, reports and charts](#alerts-reports-and-charts)
- [Agent updates](#agent-updates)
- [Backups](#backups)
- [Active Directory (optional)](#active-directory-optional)
- [Monitoring](#monitoring)
- [Uninstall](#uninstall)

## Install the server
[Download](https://github.com/ssan9876/outrider/releases) Outrider for your server's system and unpack it. You also need PostgreSQL with an empty database and a user that
owns it, and its client tools (`pg_dump`, `pg_restore`) on the server. In the unpacked folder, run:

- **Linux**, as root: `./install-server.sh server outrider.lab.local`
- **Windows**, as administrator: `powershell -ExecutionPolicy Bypass -File install-server.ps1 -Files server -PublicHost outrider.lab.local`

Both ask for the database connection, such as `Host=127.0.0.1;Database=outrider;Username=outrider;Password=...`. For unattended use, set it as the environment variable `BEACON_DATABASE`.
If you [built](../README.md#build) Outrider yourself, the scripts are in `deploy` and the server folders in `out`.

What the scripts change: they add the program, a service with its own limited account, a protected data folder, and on Windows two firewall rules (ports 8443 and 8444) and an event log source.
On Linux, open the two ports yourself if a firewall is on.

The last value is the address agents will use. Prefer a name to an IP address, because agents cannot be moved to another address later without a new install package. Open `https://<server>:8443` and enter the setup token
from the server's data folder: `/var/lib/beacon` or `C:\ProgramData\Beacon\Server`.
The browser warns about the certificate because the server creates its own.

**Keep copies of the backups on another machine** (see [Backups](#backups)). Losing `certs/ca.key` means every device must enroll again.

### Upgrade
Unpack the new version and run its install script again. The address is not needed this time. The script
1. checks that the new version can run on this machine,
2. stops the server and makes a [backup](#backups) with the old version,
3. starts the new version, which updates the database, and waits until it answers.

If it does not answer within 5 minutes, the script brings back the old version and the data from the backup, and says so. If the backup fails, nothing is changed. A very large database may
need longer: set `BEACON_START_SECONDS` on Linux or `-StartSeconds` on Windows. `--no-backup` or `-NoBackup` upgrades without a way back.

To go back later, install the older version again and [restore](#backups) the backup from before the upgrade. Everything since then is lost. Agents that already updated themselves keep
their newer version.

## Sign-in and roles
- **Viewers** look, **operators** also run saved scripts, deploy and approve, and **administrators** also change settings, scripts and software.
- Administrators and operators need an authenticator app, which they set up at their next sign-in. A browser can be remembered for 30 days.
  Ten recovery codes help when the phone is lost, and another administrator can reset the app under **Users**. If nobody can sign in, run
  `sudo -u beacon /opt/beacon/beacon-server reset-mfa <username>` on the server. For a test lab, `"RequireMfa": false` in the `Beacon`
  section of `settings.json` makes the app optional.
- **Sessions** end after 8 hours without use, and after 12 hours in any case. Signing out ends the session in that browser at once.
- **Limit viewers and operators to groups** under **Users**. They then see and manage only those devices. They cannot change groups, approve
  devices or updates, or stop work that also covers other devices. Domain accounts appear there after their first sign-in and cover all devices until then.
- **Second approval** (**Settings**, off by default): scripts and deployments from a chosen number of devices wait until a different administrator
  approves them, and so do questions with a script of your own. The questions that come with Outrider never wait. It prevents mistakes, but not a dishonest administrator, who can change the setting or add an account. The audit log shows both.
  Patching follows its own approvals and is not included.

## Add PCs
1. In the console, open **Enrollment**, choose **Create install package** and extract the zip.
2. Run `install.cmd` as administrator, by hand or as a late step in an imaging tool. It is silent; exit code 0 or 3010 means success.
   To put the agent inside an image, run `install.cmd /image` on the reference PC instead. PCs deployed from it enroll themselves.
   Keep the MSI file name: Windows refuses to reinstall the same version from a renamed file (error 1603).
3. Approve the devices if the package requires it. Under **Devices > Pending**, tick some, or choose **Approve all**, which lists the names first. It covers every page and
   respects the search. Possible duplicates are left for you to look at.

**A continuous key** has no end date and no device limit, for example for an image or a shared folder that you use for years. Tick it when you create the package. Revoke it under **Enrollment** at any time; devices that already joined stay.

### Automatically, with an imaging or deployment tool
Create one package and use it for every PC. Server address, server certificate and key are inside, so there is nothing to configure on the PC:
1. Under **Enrollment > Create install package**, tick **Continuous key**, and choose who approves:
   - **Automatic if the PC is in your domain** suits PCs that join the domain. All others wait for you.
   - **Automatic for every device with this key** needs no domain. Anyone who gets hold of the key can add a device, which then receives what is meant for all devices or
     for groups that it matches. So let only the tool read the folder.
2. Extract the zip to the tool's source folder.
3. In Configuration Manager, OpenSite or a similar tool, create an application or program that runs as SYSTEM, whether or not a user is signed in:

| Setting | Value |
|---|---|
| Install | `install.cmd` (on Linux `sh install.sh`) |
| Uninstall | `msiexec /x beacon-agent-x64.msi /qn` |
| Detection | The file `C:\Program Files\Beacon\Agent\beacon-agent.exe` exists |
| Success codes | 0, and 3010 for a needed restart |

In a task sequence, run it late: in full Windows, after the PC has its final name and has joined the domain. Tags that you enter for the package are given to every device that uses it, so a group
with a rule for the tag can deploy its software right away. Do not detect a certain version, because agents update themselves.
Outrider does not install updates on PCs with the Configuration Manager client.

Enrolled devices need no key any more. Their certificate is valid for a year, and they renew it by themselves about four months before it ends.
A device that stays off for four months or longer can lose its certificate. Run a new install package on it, and it enrolls again as a new record.

If a re-imaged PC shows up twice, open the newer record and choose **Merge records** to keep its history.

On a PC, `"C:\Program Files\Beacon\Agent\beacon-agent.exe" status` shows its state (exit code 0 enrolled, 1 waiting, 2 sealed in an
image, 3 not configured). Other commands: `inventory`, `configure <file> [--image]`, `unseal`, `reset`. Messages go to the
Windows Application event log. Uninstalling removes the device's key and settings.

### Linux
Choose a Linux system for the package. A package only for Linux is a `.tar.gz`; one for both systems is a zip. Then:
```
tar xzf outrider-agent-linux.tar.gz
sudo sh outrider-agent/install.sh
```
For an image, run `install.sh --image` and empty `/etc/machine-id` before capturing. `sudo outrider-agent status` shows the state,
`journalctl -u outrider-agent` the messages, and `sudo outrider-agent uninstall` removes the agent.

`sudo outrider-agent updates` lists missing updates.

It needs systemd, OpenSSL and glibc on x64 or Arm64. Alpine does not work. The device's key is in a file that only root can read. Containers are
recognized by `/etc/machine-id`, because they would otherwise share the hardware ID of their host. Give each clone its own.

## Questions, actions and groups
- **Questions** read something from devices, such as free disk space or a pending restart, and count the answers as they arrive.
  Select answers to start an action on exactly those devices or save them as a group.
- **Actions** run a script, after you confirm the number of devices. You can limit how many devices run it at the
  same time and stop after a number of failures. Offline devices run it if they return in time.
- **Each script is for one system.** Windows runs PowerShell as SYSTEM. Linux runs bash as root, or the program in a first line such as
  `#!/usr/bin/python3`. A group may hold both; a script only reaches the devices of its system.
- **Groups** are chosen by hand or follow rules: name, system, operating system, tag, domain, AD location or group, IP address, software, model.
- **Scripts** is the library. Viewers see results but no action output, operators run what is in the library, and only administrators write scripts.

Agents need version 0.4 or later. Each order is signed for one device, expires, and runs at most once. If a PC stops in the middle,
the result is reported as unknown and the script is not repeated. When you stop an action, you can also end it where it is running now, together
with programs it started (agent 0.8 or later). What the script already changed stays changed, and installers are never cut off.
Results are kept for 180 days, which you can change in **Settings**. The audit log is kept unless you set a limit of at least a year.

## Software
- **Software** is the library: an MSI, EXE, script or zip with its silent install command, an optional uninstall command, and a way to
  tell whether it is installed. Outrider suggests commands from the file type; test them on one PC first.
- **Deploy** installs it on chosen devices, now or at a set time, with a limit on simultaneous devices, retries, and a stop after too
  many failures. Devices that already have it are skipped. A lowest version turns the same deployment into an update.
- A deployment can also cover devices that match its group or rules later, so newly imaged PCs receive their programs by themselves.
- Files are checked against the signed SHA-256 before they run, and interrupted downloads continue where they stopped.
- Commands run as SYSTEM without a window. Users are not asked first, and Outrider reports a needed restart but never restarts a PC.
  Programs that users installed only for themselves are not detected.

### Software on Linux
- A library entry is for one system. For Linux it is a deb, rpm, script, program or an archive (`.tar.gz`, `.tgz`, `.tar`, `.zip`). It can also be a command
  without a file, such as `apt-get install -y nginx`, which uses the sources that are set up on the device.
- Commands run as root in bash. Installed software is recognized by its package name, a path or a shell script.
- Company Apps does not exist on Linux, so these entries cannot be offered there.

Agents need version 0.5 or later, on Linux 0.10; older ones wait until they are updated. Only administrators change the library, operators deploy from it.
Installers are stored in `packages` in the server's data folder, so plan disk space and backup size for them. To protect the network, set
`DownloadMegabitsPerSecond` (all downloads together, no limit by default) or `SimultaneousDownloads` (25) in the `Beacon` section of
`settings.json` in the data folder and restart the server.

## Patching
Outrider decides which updates are installed, on which devices and when. Windows devices download them from Microsoft, or from the
company's update server (WSUS) if policy names one. Linux devices use the package sources that are set up on them.

- **Updates** lists what devices are missing. They look every six hours; **Check for updates** asks them to look now.
- **Rings** are ordered groups of devices, each with its own weekly maintenance window, restart rule and limits. A device belongs to the
  first ring it matches. Start with a few test devices. Nothing is installed or changed on a device that is in no ring.
- **Approve** an update for the first ring, then for the next one when it has proved itself. A ring can also approve new security updates
  by itself, or take over updates from the ring before after some days, if they worked there and failed nowhere.
- Installations and restarts begin only inside the window; one that has begun may finish later. **Install now** opens a window by hand.
  Devices that keep missing their window can be updated outside it, without a forced restart.
- A ring normally turns off the system's own automatic updates on its devices, because these would otherwise install unapproved updates too.
  The earlier setting returns when a device leaves the ring, the agent is removed, or the server is silent for 30 days. Group Policy can
  overwrite this setting, so do not set the same policy there.
- Devices with a Configuration Manager client are skipped. Drivers and malware definitions are not handled.

Think twice before adding servers to a ring that always restarts devices: domain controllers and hypervisors restart like any other PC.
Agents need version 0.6 or later, on Linux 0.10.

### Patching on Linux
- It works with apt (Debian, Ubuntu) and dnf (Red Hat Enterprise Linux 8 and later, its relatives, Fedora). Others, such as SUSE and Arch, report that they are not supported.
- **A ring that covers all devices also covers Linux devices.** When a ring holds both systems, each window starts one run for each.
- One entry in the list is one source package with one version, for example "openssl 3.0.13-0ubuntu3.5 (Ubuntu 24.04)", and covers all packages built
  from it. The approved version is installed, never a newer one. When the distribution replaces a version, the new one needs its own approval.
- Distributions publish updates almost daily, so a ring can approve all other Linux updates by itself in addition to security updates. CentOS Stream
  publishes no security notices, so there everything counts as "Other".
- Packages on hold stay as they are. Nothing is removed to make an update fit, changed settings files are kept, and after a successful run old kernels that
  apt calls unneeded are removed.
- An update that fails is tried again on its own, so that it does not hold up the others.
- The ring turns off `unattended-upgrades` and `dnf-automatic`. Snap packages update themselves and are not covered.

## Self-service portal
People install apps that you offer them, without administrator rights.

- **Offer an app:** choose which devices see it, optionally which Active Directory groups, and whether it installs right away or an
  operator approves each request first. Nothing is offered until you do this.
- **On the PC:** the agent adds **Company Apps** to the Start menu. It opens a page in the user's own browser. There is no extra password.
- **Requests** wait on the Software page, and the dashboard shows how many there are. A request can be declined with a short answer that the user sees.
- Each installation is a normal software job, so its result and log are in the console, and the audit log names the Windows user.
- Group membership counts nested groups. If the domain cannot be reached, a recent answer is used for up to 8 hours; after that, apps limited to
  groups are hidden and the page says that some may be missing.

How it works: the page is served on `localhost` by a program that runs as the user, with a random port and key, and it closes after 10 idle minutes.
It talks to the agent through a named pipe that refuses callers from the network. Windows tells the agent who is asking, and the agent
passes that to the server over its own certificate connection. The server trusts a PC about who is signed in to it, so a PC that has been taken over
could request the apps offered to any user, but only for itself. PCs need agent 0.7.0 or later.

## Alerts, reports and charts
- **Alerts** are checked every five minutes: devices not seen for a long time, little disk space, approved updates that are overdue, failures, requests
  that wait, locked accounts, and problems of the server itself. They close by themselves. **Settings** has the limits.
- **Mail** goes out only about new problems, at most once an hour for each kind. A mail account's password is stored encrypted and needs STARTTLS.
- **Reports** list devices, software, installations, patching and updates, for all devices or one group, and download as CSV.
- The dashboard charts keep one count for each day, so they start on the day of the upgrade.

## Agent updates
Each server comes with its matching agent. **Settings > Agent updates** (off by default) lets agents replace themselves:
- A test group goes first. The others follow after some days, and only if it worked everywhere in the test group. At most 25 devices update at once.
  Put at least one device of each system in the test group: a Windows PC does not show whether the Linux agent works.
- An agent accepts only a newer version, signed by its own server.
- If the new agent cannot reach the server for five minutes while the old one can, the old one is put back and the device appears under **Settings** as failed.
  A restart of the PC during those minutes ends this check, so a bad version would then stay.

Agents older than 0.8.0 cannot do this. Update them once with a new install package.

## Backups
The server makes a backup every night and keeps 14, in `backups` in its data folder. **Settings > Backups** shows them and starts one by hand.
A backup holds the database, the certificate authority and the settings, so **whoever has the file can take over your devices**. Library installers are
stored next to it in `packages`; copy that folder too.

This needs the PostgreSQL client tools (`pg_dump`, `pg_restore`), at least as new as the database server. Options in the `Beacon` section of `settings.json`:
`BackupFolder`, `BackupsToKeep`, and `PostgresTools` for the tools' folder. On Linux the service may only write to its data folder, so another
`BackupFolder` also needs `ReadWritePaths=<folder>` in `systemctl edit beacon-server`. On a network share, limit access to it yourself.

If something goes wrong, look in `journalctl -u beacon-server` on Linux, or in the Application event log (source `beacon-server`) on Windows.

To restore, install the same version or a newer one, stop the service, and run:
- **Linux:** `sudo -u beacon /opt/beacon/beacon-server restore <file>`
- **Windows**, as administrator: `beacon-server.exe restore <file>` in the program folder

The current state is saved first, and this server keeps its own `settings.json`. Then start the service again.

## Active Directory (optional)
Outrider only reads from the domain, over secure LDAP (port 636). In the domain, create:
- An ordinary user for Outrider, such as `svc-beacon`, with no administrator rights
- Up to three security groups, such as `Beacon-Admins`, `Beacon-Operators` and `Beacon-Viewers`. Nested groups work

Then open **Active Directory > Connect a domain** in the console. It shows the domain controller's certificate for you to approve,
then asks for the account and groups. After that:
- People in those groups sign in as `name`, `DOMAIN\name` or `name@domain`. A local account with the same name is tried first.
  Group changes and disabled accounts take effect within about 5 minutes, also for people already signed in.
- **Active Directory** lists domain computers without the agent.
- An enrollment key can approve a waiting PC when its name matches an enabled computer in the domain. Names can be faked, so keep
  such keys short-lived. A re-imaged PC whose old record still exists waits for you, so you can merge the records.

Keep a local administrator for when the domain is unavailable; Outrider does not let you remove the last one. One domain controller
is supported per server. If the domain's own CA issued its certificate, renewals are accepted automatically.

## Monitoring
`https://<server>:8443/api/health` answers `{"status":"ok"}` with code 200 while the server and its database work, and 503 when the database does not answer. It needs no sign-in and reveals
nothing else. On the server itself, `beacon-server health` does the same with an exit code, and `beacon-server version` shows the version.

## Uninstall
Remove the agents first, while the server can still reach them. They would otherwise stay on the devices and keep looking for their server.

- **Agent on Windows:** **Settings > Apps > Outrider Agent > Uninstall**, or silently `msiexec /x beacon-agent-x64.msi /qn` with the installer from the install package. This removes the
  program, the service, the device's key and its settings, and Windows' own automatic updates work as before.
- **Agent on Linux:** `sudo outrider-agent uninstall`
- **Server on Linux**, as root: `./uninstall-server.sh`
- **Server on Windows**, as administrator: `powershell -ExecutionPolicy Bypass -File uninstall-server.ps1`

The server's settings, certificates and backups stay, so that you can install it again. `--purge` or `-Purge` removes them too; the devices can then never connect again without a new
install package. The PostgreSQL database is never touched. Delete it yourself if you no longer need it. Revoke or delete a device's record in the console as well.
