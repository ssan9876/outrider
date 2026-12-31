# Changelog

## 0.12.0 (2026-12-30)

### Added
- Continuous enrollment keys, without an end date or device limit, for images and imaging tools. The form now says plainly who approves devices.
- **Approve all** for waiting devices. It lists the names first and leaves out possible duplicates.
- Instructions for installing with Configuration Manager and similar tools.

## 0.11.0 (2026-12-30)

### Upgrade notes
- Everyone has to sign in again once after the upgrade.
- An upgrade now makes a backup first, which needs the PostgreSQL client tools on the server.

### Security
- One enrolled device can no longer hide a Windows update from the others, or have the wrong one approved. The server checks the IDs of Linux updates, and when
  Windows devices describe an update differently, the majority decides.
- Second approval also covers questions with a script of your own. Before, a script could avoid it by being called a question.
- Signing out ends the session on the server, so a copied cookie no longer works. A session lasts at most 12 hours.
- Wrong passwords sent at the same moment are all counted, so the lock after five can no longer be avoided.
- The agent port refuses requests without a valid device certificate before reading them.

### Fixed
- Deleting a group that a patch ring uses is refused. Before, its devices could move to another ring with other rules for restarts.
- A device that was off until its certificate expired can be enrolled again with a new install package, without removing the agent first.
- A device no longer gets stuck when the server fails to answer at the moment a job starts. Until the agent was restarted or the job expired, it received no further work.

### Added
- Installing: the scripts back up before an upgrade and return to the old version and its data by themselves if the new one does not start.
  `uninstall-server` removes the server. The Linux script asks for the database connection.
- `/api/health`, `beacon-server health` and `beacon-server version` for monitoring and scripts.
- Downloads built and tested by GitHub, with checksums and proof of origin.

Earlier versions were not published as downloads. Their history is in the commits and in [PLAN.md](PLAN.md).
