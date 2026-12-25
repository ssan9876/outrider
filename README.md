# Beacon (working name)

Tanium-style device management for a LAN: one server, a browser console, and an agent on each Windows PC.
See [PLAN.md](PLAN.md) for the design and phases. Phase 1 is built: enrollment, check-in, inventory,
dashboard, users and roles, and the audit log.

| Folder | Contents |
|---|---|
| `src/Beacon.Server` | Server and API (.NET 10, PostgreSQL) |
| `src/Beacon.Agent` | Windows agent |
| `src/Beacon.Contracts` | Messages shared by the two |
| `console` | Browser console (React). Builds into the server's `wwwroot` |
| `tests/Beacon.Tests` | End-to-end tests against a real server and database |
| `deploy` | Install scripts |

## Ports
- **8443**: console, for administrators
- **8444**: agents. Clients need no inbound ports

## Build
```
cd console && npm install && npm run build && cd ..
dotnet publish src/Beacon.Server -c Release -r linux-x64 --self-contained -o out/server   # or win-x64
dotnet publish src/Beacon.Agent -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out/agent-x64
```

## Install the server
You need PostgreSQL with an empty database and a user that owns it.

- **Linux:** `BEACON_DATABASE='Host=...;Database=...;Username=...;Password=...' deploy/install-server.sh out/server beacon.lab.local`
- **Windows:** `deploy\install-server.ps1 -Files out\server -PublicHost beacon.lab.local` (asks for the connection string)

The second value is the name or IP address agents will use. Open `https://<server>:8443` and enter the setup token
from the server's data folder: `/var/lib/beacon` or `C:\ProgramData\Beacon\Server`.
The browser warns about the certificate because the server creates its own.

**Back up the data folder and the database.** Losing `certs/ca.key` means every device must enroll again.

## Add a PC
1. In the console, open **Enrollment**, create a key and download `agent-config.json`.
2. On the PC, as administrator: `.\install-agent.ps1 -Agent .\beacon-agent.exe -Config .\agent-config.json`
3. Approve the device if the key requires it.

`beacon-agent inventory` prints what the agent would report, without contacting a server.

## Development
Smart App Control on Windows blocks unsigned local builds, so development uses the `tanium-lab` WSL distro:
```
wsl -d tanium-lab -u root -- bash /mnt/c/Users/seths/Documents/PROJECTS/tanium-clone/deploy/linux-dev.sh test
```
Other commands: `migrate <Name>` and `publish`. PostgreSQL listens on port 5440 and its password is in `.local/`, which git ignores.
