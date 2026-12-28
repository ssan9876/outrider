Outrider agent package for Linux

Extract every file into one folder and run this as root:

    sudo sh install.sh

It needs systemd and OpenSSL. Exit code 0 means success. To see the state afterwards:

    sudo outrider-agent status
    journalctl -u outrider-agent

PUT THE AGENT IN AN IMAGE
On the reference machine run:

    sudo sh install.sh --image

The agent stays silent on that machine. Empty /etc/machine-id before you capture the image, as for any Linux image.
A machine deployed from it enrolls itself. The image then contains the enrollment key, so protect it, and remember that
new machines cannot enroll after the key expires. To start an agent by hand: sudo outrider-agent unseal

REMOVE THE AGENT

    sudo outrider-agent uninstall

KEEP THIS PACKAGE PRIVATE
agent-config.json contains an enrollment key. Anyone who has it can add devices until the key expires, is used up or is
revoked in the console.
