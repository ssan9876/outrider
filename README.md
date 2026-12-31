<p align="center"><img src="docs/images/logo.svg" width="88" alt=""></p>
<h1 align="center">Outrider</h1>
<p align="center"><b>Know, patch and manage every PC on your network from one browser tab.</b></p>
<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-00829b" alt="License: MIT"></a>
  <a href="https://github.com/ssan9876/outrider/actions/workflows/ci.yml"><img src="https://github.com/ssan9876/outrider/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI"></a>
  <img src="https://img.shields.io/badge/server-Windows%20%7C%20Linux-0a2a33" alt="Server: Windows or Linux">
  <img src="https://img.shields.io/badge/agents-Windows%20%7C%20Linux-0a2a33" alt="Agents: Windows and Linux">
  <img src="https://img.shields.io/badge/.NET-10-0a2a33" alt=".NET 10">
  <img src="https://img.shields.io/badge/status-in%20development-ff9d4d" alt="Status: in development">
</p>
<p align="center">
  <a href="https://github.com/ssan9876/outrider/releases">Downloads</a> · <a href="#quick-start">Quick start</a> · <a href="docs/guide.md">Guide</a> · <a href="#how-it-works">How it works</a> · <a href="PLAN.md">Plan and test status</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <img src="docs/images/dashboard-light.png" alt="The Outrider dashboard: 56 managed devices, what needs attention, operating systems and charts">
</picture>

Outrider is device management for a LAN: one server, a browser console, and an agent that rides along on each Windows or Linux
machine and reports back. It runs entirely on your own network, with no cloud account.

> [!WARNING]
> **In development, for test labs only.** The server can run code as SYSTEM or root on every device it manages. The files are
> not code-signed yet, and there has been no independent security review.

## What it does

| | |
|---|---|
| **Live questions** | Ask every PC something, such as free disk space, and watch the answers arrive in seconds |
| **Actions** | Run PowerShell, bash or Python scripts on chosen devices, with limits and results for each device |
| **Patching** | Approve Windows and Linux updates, and roll them out in rings with maintenance windows |
| **Software** | Install, update and remove MSI, EXE, deb, rpm and script packages, now or on a schedule |
| **Self-service portal** | People install the apps you offer them, without administrator rights (Windows) |
| **Inventory** | Hardware, software, disks, network and missing updates, with groups and tags |
| **Install packages** | One silent command for new PCs or your imaging tool. Cloned images enroll as separate devices |
| **Active Directory** | Sign in with domain accounts, target by location or group, and find PCs without the agent (optional) |
| **Safety** | Sign-in codes, roles, second approval, audit log, alerts, reports, nightly backups and agent updates |

<table>
<tr><td width="50%">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/question-dark.png">
  <img src="docs/images/question-light.png" alt="The question Free disk space, with answers counted across 50 devices">
</picture>

</td><td width="50%">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/patching-dark.png">
  <img src="docs/images/patching-light.png" alt="The patching page, with updates, how many devices miss them, and the rings they are approved for">
</picture>

</td></tr>
<tr><td align="center">Ask a question, then act on exactly the devices that gave an answer</td><td align="center">Approve updates for a pilot ring first, then for everyone else</td></tr>
</table>

<sub>The screenshots show a demo with invented devices.</sub>

## How it works

```mermaid
flowchart LR
    admin["Administrator's browser"] -- "HTTPS 8443" --> server
    subgraph lan [Your network]
        server["Outrider server<br/>Windows or Linux"] --- db[(PostgreSQL)]
        win["Windows agents"] -- "8444, own certificate" --> server
        lin["Linux agents"] -- "8444, own certificate" --> server
    end
    ad["Active Directory<br/>optional, read-only"] -.- server
```

- **Agents call the server**, never the other way round, so clients need no inbound ports. They check in every minute and keep a live connection for instant work.
- **Every device has its own certificate**, issued by the server's private certificate authority, and can be shut out at any time.
- **Every job is signed** for one device and expires. Agents refuse anything altered, repeated or meant for another device.
- **Sized for 1,000 devices**, tested with simulated ones.

## Quick start

1. [Download](https://github.com/ssan9876/outrider/releases) Outrider for your server and unpack it, or [build](#build) it. Create an empty PostgreSQL database with a user that owns it.
2. Install the server from the unpacked folder. The last value is the name that agents will use. Both scripts ask for the database connection:
   ```powershell
   # Windows, as administrator
   powershell -ExecutionPolicy Bypass -File install-server.ps1 -Files server -PublicHost outrider.lab.local
   ```
   ```bash
   # Linux, as root
   ./install-server.sh server outrider.lab.local
   ```
3. Open `https://<server>:8443` and enter the setup token from the server's data folder: `/var/lib/beacon` or `C:\ProgramData\Beacon\Server`.
4. Under **Enrollment**, create an install package and run its `install.cmd` or `install.sh` on a test machine.

The [guide](docs/guide.md) covers everything else: roles, patching, software, the portal, Active Directory, backups, upgrades and [removal](docs/guide.md#uninstall).

## Build

On Windows, with the .NET 10 SDK and Node.js:
```powershell
powershell -ExecutionPolicy Bypass -File deploy\build.ps1
```
This fills `out\` with `server-win-x64`, `server-linux-x64` and the agents. Each server folder includes the agents, which it needs to
create install packages. The install scripts are in `deploy`. The version is set in `Directory.Build.props`. [Making a release](docs/releasing.md) explains the downloads.

## Project layout

`beacon` is the internal codename. Services, folders, settings and source code use it.

| Folder | Contents |
|---|---|
| `src/Beacon.Server` | Server and API (.NET 10, PostgreSQL) |
| `src/Beacon.Agent` | Windows agent, and the code that both agents share |
| `src/Beacon.Agent.Linux` | Linux agent |
| `src/Beacon.Installer` | Agent MSI (WiX 5, builds on Windows only) |
| `src/Beacon.Contracts` | Messages shared by server and agent |
| `console` | Browser console (React, TypeScript). Builds into the server's `wwwroot` |
| `tests/Beacon.Tests` | End-to-end tests against a real server and database |
| `tests/install` | Installs, upgrades, breaks and removes a server on a throwaway machine |
| `deploy` | Build and install scripts |

## Development
Smart App Control on Windows blocks unsigned local builds, so development uses the `tanium-lab` WSL distro:
```
wsl -d tanium-lab -u root -- bash deploy/linux-dev.sh test
```
The tests start their own Samba AD domain in an isolated network (`deploy/test-domain.sh`; needs the samba, samba-ad-dc and
ldb-tools packages, with their services disabled). `deploy/test-domain.sh reset` deletes it.
Other commands: `migrate <Name>` and `publish`. `FILTER=Category=Load` runs the 1,000-device test. PostgreSQL listens on port 5440 and its password is in `.local/`, which git ignores.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

There is no telemetry, and nothing is sent to the authors. The agent reports only to the server that the person installing it has chosen: the device's name, hardware, network
addresses, installed programs, missing updates, who is signed in, and the results of the jobs that this server's administrators start. The server connects
to its PostgreSQL database and, if an administrator sets them up, to Active Directory and a mail server. Updates come from Microsoft or from the sources that are set up on
the device, whose own privacy policies apply. People who use managed devices should be told what their organization collects.

## Code signing policy

Windows downloads are not signed yet; the project is applying to SignPath Foundation. Once it is accepted, this applies:

> Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

- **Committers and reviewers:** [ssan9876](https://github.com/ssan9876)
- **Approvers:** [ssan9876](https://github.com/ssan9876)

Changes by anyone else are reviewed by a committer before they are merged. Only files that GitHub builds from this repository are signed, and an approver has to agree to
every release. [Details](docs/releasing.md#signing) · [Privacy](#privacy) · [Report a problem](SECURITY.md)

## Security and contributing

Please report vulnerabilities [privately](SECURITY.md). Bug reports and pull requests are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). What changed is in the [changelog](CHANGELOG.md).

## License

[MIT](LICENSE). Bundled components and their licenses are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Inspired by Tanium's way of working. Outrider is an independent project, not affiliated with or compatible with Tanium.
