# Security policy

Outrider can run code as SYSTEM or root on every device it manages, so reports about its security are very welcome.

## Report a vulnerability
Please **do not open a public issue**. Use [Report a vulnerability](https://github.com/ssan9876/outrider/security/advisories/new) on GitHub, which only the
maintainers can read. Helpful: the version, what an attacker needs to begin with (nothing, network access, an enrolled device, a viewer account), and
the steps.

You can expect a first answer within 7 days. We will agree on a date for publishing, normally after a fixed version is available and at most 90 days
after the report. You will be credited unless you prefer not to be. There is no paid reward.

If a signed file of this project behaves in a way it should not, report it the same way.

## Supported versions
Only the newest release gets fixes. Outrider is in development and meant for test labs; there has been no independent security review yet.

## What counts
Of particular interest:
- Running something on a device without being an administrator or operator of its server
- Reaching the server's functions without signing in, or more of them than the role or device groups allow
- One enrolled device affecting other devices
- Getting a device to accept another server, or an altered job, installer or agent update
- An ordinary user of a PC gaining more rights through the agent

Known limits, which the [guide](docs/guide.md) explains:
- Administrators can run anything on every device. Second approval prevents mistakes, not a dishonest administrator.
- Whoever can read the server's data folder or a backup can take over its devices.
- Devices report their own name, domain and system, and groups with rules rely on that. A device that has been taken over can therefore pretend to belong
  to another group and receive what is meant for that group. For sensitive scripts and software, choose devices by hand.
- One Linux device can report a genuine update of its distribution as a security update, which a ring with automatic approval then approves.
