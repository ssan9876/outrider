Outrider agent package

Extract every file into one folder. Run this as administrator, or as SYSTEM from your imaging tool:

    install.cmd

It is silent. Exit code 0 means success and 3010 means success but a restart is needed.
Log: C:\Windows\Temp\beacon-agent-install.log

RECOMMENDED: INSTALL AFTER IMAGING
Run install.cmd as a late step in your imaging tool, in full Windows, after the PC is renamed and joined to the domain.

CONFIGURATION MANAGER, OPENSITE AND SIMILAR TOOLS
Extracted folder as the source, then:
    Install:    install.cmd
    Uninstall:  msiexec /x beacon-agent-x64.msi /qn
    Detection:  the file C:\Program Files\Beacon\Agent\beacon-agent.exe exists
    Context:    system, whether or not a user is signed in
To let new devices in without approving them, choose automatic approval when you create the package.

ALTERNATIVE: PUT THE AGENT IN THE IMAGE
On the reference PC run:

    install.cmd /image

The agent stays silent on that PC, including after a restart. A PC deployed from the image enrolls itself once Windows
setup has finished. The image then contains the enrollment key, so protect it, and remember that new PCs cannot enroll
after the key expires, unless it is a continuous key. To start an agent by hand:

    "C:\Program Files\Beacon\Agent\beacon-agent.exe" unseal

KEEP THIS PACKAGE PRIVATE
agent-config.json contains an enrollment key. Anyone who has it can add devices until the key expires, is used up or is
revoked in the console.
