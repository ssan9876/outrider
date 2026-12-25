# Beacon (working name)

Tanium-style device management for a LAN: one server, a browser console, and an agent on each Windows PC.
See [PLAN.md](PLAN.md) for the design and phases. Phases 1 and 2 are built: enrollment, check-in, inventory, dashboard,
users and roles, the audit log, install packages for imaging tools, and record merging for re-imaged PCs.

| Folder | Contents |
|---|---|
| `src/Beacon.Server` | Server and API (.NET 10, PostgreSQL) |
| `src/Beacon.Agent` | Windows agent |
| `src/Beacon.Installer` | Agent MSI (WiX 5, builds on Windows only) |
| `src/Beacon.Contracts` | Messages shared by server and agent |
| `console` | Browser console (React). Builds into the server's `wwwroot` |
| `tests/Beacon.Tests` | End-to-end tests against a real server and database |
| `deploy` | Install scripts |

## Ports
- **8443**: console, for administrators
- **8444**: agents. Clients need no inbound ports

## Build
On Windows, with the .NET 10 SDK and Node.js:
```
powershell -ExecutionPolicy Bypass -File deploy\build.ps1
```
This fills `out\`: `server-win-x64`, `server-linux-x64` and the agent MSIs. Each server folder includes the MSIs, which it needs to
create install packages. The version is set in `Directory.Build.props`.

## Install the server
You need PostgreSQL with an empty database and a user that owns it.

- **Linux:** `BEACON_DATABASE='Host=...;Database=...;Username=...;Password=...' deploy/install-server.sh out/server-linux-x64 beacon.lab.local`
- **Windows:** `deploy\install-server.ps1 -Files out\server-win-x64 -PublicHost beacon.lab.local` (asks for the connection string)

The second value is the name or IP address agents will use. Open `https://<server>:8443` and enter the setup token
from the server's data folder: `/var/lib/beacon` or `C:\ProgramData\Beacon\Server`.
The browser warns about the certificate because the server creates its own.

**Back up the data folder and the database.** Losing `certs/ca.key` means every device must enroll again.

## Add PCs
1. In the console, open **Enrollment**, choose **Create install package** and extract the zip.
2. Run `install.cmd` as administrator, by hand or as a late step in an imaging tool. It is silent; exit code 0 or 3010 means success.
   To put the agent inside an image, run `install.cmd /image` on the reference PC instead. PCs deployed from it enroll themselves.
3. Approve the devices if the package requires it. **Devices > Pending** can approve many at once.

If a re-imaged PC shows up twice, open the newer record and choose **Merge records** to keep its history.

On a PC, `"C:\Program Files\Beacon\Agent\beacon-agent.exe" status` shows its state (exit code 0 enrolled, 1 waiting, 2 sealed in an
image, 3 not configured). Other commands: `inventory`, `configure <file> [--image]`, `unseal`, `reset`. Messages go to the
Windows Application event log. Uninstalling removes the device's key and settings.

## Development
Smart App Control on Windows blocks unsigned local builds, so development uses the `tanium-lab` WSL distro:
```
wsl -d tanium-lab -u root -- bash deploy/linux-dev.sh test
```
Other commands: `migrate <Name>` and `publish`. `FILTER=Category=Load` runs the 1,000-device test. PostgreSQL listens on port 5440 and its password is in `.local/`, which git ignores.
