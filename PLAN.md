# Tanium-style endpoint management: build plan

Status 2026-12-29: phases 1 to 9 are built. The product is called **Outrider**; `beacon` stays as the internal codename.

- **Phases 1 and 2** were tested with the server on Ubuntu 24.04 and Windows Server 2025 (0.1.0 only), and the x64 agent on Windows Server 2025:
  install, upgrade, repeat install, certificate renewal, uninstall, two clones of one image, a sysprepped image, and merging a re-imaged PC.
- **Phase 3** passes against a Samba AD domain. On a real Windows domain, connecting, syncing, signing in as an administrator, and automatic approval of a
  domain-joined PC work, and a PC whose name is already in use waits for a person.
- **Phase 4** was tested with the x64 agent on Windows Server 2025 (every built-in question and action, time limits, large output, restarts,
  offline delivery) and with 1,000 simulated devices, which all answered one question in 4 seconds.
- **Phase 5** was tested with the x64 agent on Windows Server 2025: MSI, zip and command packages, update, uninstall, failures with their log, time limit,
  retries, a set start time, stopping, and 900 MB downloads interrupted by restarts of the agent and the server. In the load test, 1,000 simulated devices each installed a 2 MB package in 30 seconds, 50 at a time.
- **Phase 6** was tested with the x64 agent on Windows Server 2025 and real updates from Microsoft: scan, only the approved update installed, a
  maintenance window that opened by itself, a cumulative update with a restart and the report after it, and Windows' own update setting coming back
  when the device left the ring, the ring was deleted or the agent was uninstalled. The load test includes 1,000 devices reporting and installing
  updates. Covered only by automated tests or not at all: WSUS, promotion between rings on real devices, the restart warning with someone signed
  in, stopping during a download, and catching up outside the window.
- **Phase 7** was tested with the x64 agent on Windows Server 2025 and a signed-in user without admin rights: the Start menu shortcut, the page in
  Edge, the user's identity in the audit log, an app that installs right away, one that needs approval, a failed installation, the pipe refusing another
  computer, and uninstall removing the shortcut. Covered only by automated tests: declining with an answer. Offers limited to AD groups have only
  been tested against test directories, not a real Windows domain. Not tested: two users signed in to one PC, browsers other than Edge, and portal traffic in the load test.
- **Phase 8** was tested with the server on Ubuntu 24.04 and the x64 agent on Windows Server 2025: ending a running script together with a program it
  started, an agent that replaces itself, waits for a running script first, and returns to the old version when the new one cannot check in, and a restore after
  the certificates were lost, with the device still trusting the server. Browser tests cover sign-in codes, second approval, limited accounts, settings,
  alerts, reports and charts. With 1,000 simulated devices all checking in at once, the server answers within 3 seconds. The security review was done by the
  author of the code, not independently. Covered only by automated tests: alert mail (against a test mail server) and the waiting time after the test group.
- **Phase 9, first part,** was tested with the Arm64 agent on Ubuntu 24.04 (in WSL, with systemd): install, repeat install, image mode with a new machine ID,
  uninstall, inventory, every built-in question, bash and Python scripts, stopping a script with its background programs, and four agent updates: a good one, one
  that does not start, one that starts but never checks in and was rolled back after five minutes, and another good one. Automated tests check that work for
  one system never reaches the other. Tested on real machines: Ubuntu 24.04 (Arm64)
  and Debian 13 and Rocky 9 containers (x64) with every built-in Linux question and action, updates, rollback, image mode and removal; and Windows Server 2025 with the
  update from 0.8.0, rollback, scripts, software and one Windows update. Virtual machines followed with 0.10.2 (next entry).
- **Phase 9, second part** (0.10: software and updates on Linux) was tested in the lab on Ubuntu 24.04 (Arm64) and in Debian 13 and Rocky 9 containers (x64):
  software from a file and from the system's sources, 30 updates on Debian and 94 on Rocky with their security notices, without interrupting the agent; needrestart, a package on
  hold, a package that fails, a source that is down, a restart ordered by a ring, and automatic updates that return when the ring or the agent goes. On Windows Server 2025: agent
  update from 0.9.0, software from a zip and a script, version checks, exit codes and one update. The first real update window ran on BEACON-TEST with two security updates and a
  restart. Virtual machines with 0.10.2: Rocky 9 (32 updates) and Fedora 45 with dnf 5 (86), both with SELinux enforcing, a new kernel
  and a restart ordered by the ring; and Debian 13 with a new kernel package. They showed that no update could start under SELinux before 0.10.2, because systemd may not take over the agent's
  pipes there. Windows 11 25H2 with Secure Boot and TPM: agent, MSI packages (install, upgrade, uninstall, failure), three updates, the restart notice for an ordinary user, and the
  portal with two local users signed in one after the other. MSI packages also on Windows Server 2025. The server on Windows Server 2025 with
  PostgreSQL 16 (0.10.2 and 0.10.3): install, restart, upgrade, jobs, software, agent updates, backups, refused restores, and a rebuild from only the backup with a new database
  password, after which both devices reconnected by themselves. It showed that the server could not write to the Windows event log before 0.10.3. **Not tested yet:** Arm64 Windows; WSUS; alert mail through a real mail server; apps offered to a group of a real domain; and two people signed in at the same moment.

- **0.11.0** came out of a code review. Fixed: seven problems with updates, rings, approvals, sessions, sign-in, expired certificates and the agent port, and one that could leave a device without
  further work; [CHANGELOG.md](CHANGELOG.md) lists them. New: CI, release builds, and an installer that undoes a failed upgrade. Tested on Ubuntu 24.04 (Arm64, in a container): install, upgrade
  from 0.10.3 with its data, a broken version that damages the database, a failing backup, and removal.

## 1. Decisions

| Topic | Decision |
|---|---|
| Purpose | Real-time device visibility, scripts, software deployment, patching, self-service portal |
| Imaging | **Not included.** Any imaging tool can install our agent (section 4) |
| Relation to `sccm-clone` | Separate product: no shared code, server, database or agent |
| Server | Windows Server or Linux, from one codebase |
| Console | Browser only |
| Clients | Windows, and Linux with fewer features so far. macOS not planned |
| Scale and network | 1,000 devices, LAN only |
| Directory | On-premises AD, optional and read-only |

"Tanium-style" means similar concepts with original code, name and artwork. It will not talk to real
Tanium clients or servers. Tanium's peer-to-peer client chain is not copied; 1,000 devices do not need it.

## 2. Architecture

```
 Admin console (browser) --HTTPS--+
 Self-service portal -----HTTPS--+|
                                 vv
                     +---------------------------+
                     | SERVER (Windows service   |      PostgreSQL
                     |  or Linux systemd)        |<---> (local or remote)
                     | API, jobs, live questions |
                     | package files, AD sync    |----> AD (LDAPS, read-only)
                     +-------------^-------------+
                                   | outbound HTTPS only
                     +-------------+-------------+
                     | AGENT (Windows service)   |
                     +---------------------------+
```

| Part | Choice | Why |
|---|---|---|
| Server and agent | C# / .NET 10 | Windows service and systemd support, good Windows API access |
| Database | PostgreSQL | Same on both systems, comfortable at this scale |
| Console and portal | React + TypeScript | Served by the server, nothing to install |
| Agent installer | MSI, x64 and Arm64 | Works with GPO, imaging tools and silent installs |

### How agents communicate
- **Regular check-in**, every 60 seconds by default with random jitter. It reports status and collects
  work, and it is the reliable path. At 1,000 devices this averages about 17 requests per second.
- **Live connection**, opened outbound by the agent and kept open. This lets questions and "run now"
  actions reach online devices in seconds. If it drops, the check-in still delivers the work.
- Clients need no inbound firewall ports. Offline devices collect unexpired work when they return.

## 3. Features

- **Dashboard:** online/offline, patch compliance, failed jobs, OS versions, low disk, recent activity.
- **Devices:** hardware, software, users, network, patches and job history, with search and tags.
- **Live questions:** pick a sensor and a filter, such as "free disk space on Windows 11 PCs", and watch
  answers arrive. Any answer can become a target for an action. Sensors ship built in; admins can write more.
- **Groups:** manual, rule-based, or by AD OU/group.
- **Actions:** run PowerShell or commands with live results, expiry and a concurrency limit.
- **Software:** MSI/EXE/script packages with install, uninstall and detection rules, schedules and retries.
- **Patching:** scan, approve, roll out in rings, maintenance windows, deadlines, reboot prompts.
- **Self-service portal:** users install apps offered to them, optionally after admin approval.
- **Installer Builder:** see section 4.
- **Reports, alerts and audit log.**

## 4. Working with an imaging tool

The Installer Builder produces a zip with these files, plus a README:

| File | Contents |
|---|---|
| `beacon-agent-x64.msi` and/or `-arm64.msi` | Standard agent, identical for everyone, so it can be signed once |
| `agent-config.json` | Server address, server certificate pin, enrollment key. Tags belong to the key on the server. The portal shortcut is part of the MSI |
| `install.cmd` | Silent install with standard exit codes (0 success, 3010 reboot needed) |

The contract is simple: **run one silent command as administrator**. No plugin or API is needed, so it should
suit SCCM, MDT, Intune, Group Policy, the `sccm-clone` project, or a USB stick.

**Method A: install after imaging (recommended).** The imaging tool runs `install.cmd` as a late step in
full Windows, after rename and domain join. The key never sits in a stored image, and the image never holds an old agent.

**Method B: bake into the image.** `install.cmd /image` installs the agent sealed:
1. It records the reference PC's hardware identity and does not enroll or contact the server.
2. It stays sealed when the reference PC restarts.
3. After deployment, it enrolls once Windows setup has finished and it sees different hardware or a
   newly generalized (sysprep) Windows. An admin can also unseal it by command.
4. It creates its own unique key at that point, so clones never share an identity.

**Re-imaged devices** are matched by hardware identity and offered for merging into the existing record, so
history is kept. Suspected duplicates are flagged, not merged silently.

## 5. Active Directory

Optional, using a low-privilege account over LDAPS. Works from either server OS.

- Console sign-in, with AD groups mapped to roles
- Computer, OU and group sync, for the coverage report now and for targeting from phase 4
- Coverage report: AD computers with no agent, plus stale or disabled computers
- Automatic enrollment approval, where an AD match is **combined with a valid key**. A computer name alone
  is easy to fake, so it is never enough
- Portal single sign-on and apps by AD group
- One local emergency admin account, for when AD is down

## 6. Security

The server can run code as SYSTEM on every device, so these ship with the feature they protect:

- TLS everywhere; each agent holds its own private key and certificate, and can be revoked.
- Enrollment keys expire, have a device limit, and can be revoked. New devices can require approval.
- Jobs are signed, addressed to specific devices and expire. Agents reject altered, replayed or misaddressed jobs.
- Package files are checked by SHA-256 before running.
- Roles are scoped to device groups (phase 8). Every admin action goes to the audit log.
- Large actions show the device count and need confirmation; optional second-admin approval (phase 8).
- Secrets are encrypted at rest. No default passwords. MFA before use on real devices.

## 7. Build phases

| # | Phase | Done when |
|---|---|---|
| 1 | **Foundation:** server, database, local sign-in, roles, audit log, agent enrollment, check-in, inventory, dashboard | A Windows PC enrolls and shows inventory; the server runs on both Windows and Linux |
| 2 | **Installer Builder:** MSI, config, image mode, approval | A PC installs from the zip silently; two clones of one image enroll as two devices |
| 3 | **Active Directory:** sign-in, sync, coverage report | You sign in with a test-domain account and see which computers lack the agent |
| 4 | **Live questions and actions** | A question returns answers in seconds; a script runs on a chosen group |
| 5 | **Software deployment** | A package installs on a schedule, with success and failure shown per device |
| 6 | **Patching** | A test ring is patched in its maintenance window, then promoted to the next ring |
| 7 | **Self-service portal** | A user signs in and installs an approved app without admin rights |
| 8 | **Hardening:** MFA, alerts, reports, agent self-update, backup/restore, upgrades, security review | Simulated 1,000-agent load test passes |
| 9 | **Linux agent.** Enrollment, inventory, questions, actions, install packages, agent updates, software deployment, system updates | A Linux machine enrolls from a package and answers questions; a PowerShell script can never reach it |

## 8. Risks

| Risk | Handling |
|---|---|
| **Large downloads.** 500 MB to 1,000 PCs takes over an hour on a fully used 1 Gbps link | Staggered starts, bandwidth limits, resumable downloads. Cache servers later if needed |
| **Patch policy conflicts.** GPO, WSUS or an SCCM client may already control updates | Detect and warn. Patching stays off until an admin chooses which tool is in charge |
| **Two management agents on a PC** | Check for pending reboots and running installs first. Do not assign the same app or patches in both tools |
| **Bad script or patch sent widely** | Rings, concurrency limits, automatic stop on failure rate |
| **Bad agent update cuts off devices** | Staged rollout, automatic rollback if the new version cannot check in |
| **Unsigned agent** can trigger security warnings | Fine for the lab; get a code-signing certificate before wider use |

## 9. Needed for testing

- PostgreSQL and a Linux environment (WSL is present on this PC)
- One or more Windows test VMs that can be safely reset
- From phase 3: test-domain address, a read-only account, and its LDAPS certificate

This PC is Arm64, so x64 agent builds also need testing on an x64 machine. Its Smart App Control blocks unsigned local
builds, so the agent and the Windows server must be tested on another Windows machine or VM.
