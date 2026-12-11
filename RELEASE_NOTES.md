A safety and transparency update for 1.2.1. No new features: it makes the manager easier to check, and less likely to be flagged by antivirus tools.

- **Setup.exe instead of Install.bat**: extract the zip and double-click `Setup.exe`.
- **Fewer files**: the download holds only the programs, the control panel and their documents (14 files instead of 38). The source code is on GitHub.
- **One program instead of two**: the small `MXB Manager.exe` launcher is gone. `MxbManager.exe` brings up a running manager by itself, and your shortcuts are switched over automatically.
- **Checked updates**: Update now checks the download against the release's SHA-256 checksum before installing, and updates itself without a hidden script.
- **Program details**: the programs now say what they are, who made them and their version (Properties → Details).
- **Update check switch**: Settings → Updates & About → *Check for updates when the control panel opens*.
- **Uninstall**: Settings → Updates & About → Uninstall… removes the firewall rules, router port openings and shortcuts.
- **playit installer check**: the setup only runs playit's installer after Windows confirms its signature.
- **Open source**: MIT licence. The README lists every internet connection and every change outside the manager's folder.
- **Built by GitHub Actions** from the tagged source, with SHA256SUMS.txt and GitHub build provenance (`gh attestation verify`).

Your settings, players, bans and stats are kept.
