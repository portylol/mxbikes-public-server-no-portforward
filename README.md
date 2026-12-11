# MXB Server Manager

Made by **Aidyn** · [Discord server](https://discord.gg/vu7sV8kNUc) · [GitHub](https://github.com/portylol/mxbikes-server-no-portforward) · Suggestions and bug reports: hvhh121411@gmail.com · Free and open source ([MIT licence](LICENSE))

A free control panel for an **MX Bikes dedicated server** on Windows. It runs next to your server and gives you:

- **Dashboard and live console**: start, stop and restart the server, send console commands and see the server output live.
- **Players**: who's online, full player history, name changes and private notes. Each player has a card showing their sessions, traffic and punishments.
- **Punishments**: warn, kick, temp ban, permanent ban and unban, each with a reason and the admin's name.
  - Warnings count up to a limit, then punish automatically.
  - Banned players who try to rejoin are shown the reason, who banned them and when it expires, then removed (30 seconds after joining by default).
  - **Whitelist-only mode**: only players on your whitelist can stay on the server.
- **Discord bot (optional)**: slash commands to manage players from Discord, plus log channels.
  - **Account linking**: players connect their Discord account to their game account. Banned linked players are refused at the door and get a Discord DM saying who banned them, why and for how long. Their roles are removed and they get a Banned role, so they only see your appeal channel.
  - **Moderate Discord members**: `/member warn`, `/member ban`… work on Discord users. If they've linked a rider, the rider gets the same punishment (bans go in the game's blacklist).
  - **Tickets**: private ban appeals, player reports and "someone linked my MX Bikes account" problems, with buttons for staff to unban, punish or remove the link.
  - **Player reports**: `/reportplayer` (rider, reason, Medal/YouTube clip) goes to your report channel. Staff click No action / Warn / Kick / Temp ban / Ban, and the reporter is DMed the decision.
  - **Quick setup**: the separate **MXB Server Setup** bot builds a whole Discord server for you and gives a code that fills in every ID here.
  - **Require Discord**: optionally, only players who are in your Discord with a linked account can play.
  - Lock or turn off each command on its own, change what the bot says, and choose what `/player` shows to normal members.
- **Webhook logging (optional)**: send different kinds of logs (joins, chat, punishments, server, alerts…) to different channels.
- **Network**: an optional relay port with per-connection traffic, IP blocking, and playit.gg tunnel status.
- **Logging you control**: turn each log type on or off and clear stored data per type from Settings.
- **Its own app window** with Discord-style settings. The manager console and the game server window can both run in the background (tray icon).
- **One-click updates**: Settings → Updates & About (or the footer) checks GitHub for a newer version. Only when you click **Update now** does it download it, check it against the release's SHA-256 checksum, install it and restart the manager. No setup wizard, and your settings, players, bans and stats are kept.

Everything is configured from the control panel. Nothing is tied to one person or one PC.

---

## Requirements

- Windows 10 or 11 (uses .NET Framework 4.8, which is already part of Windows).
- An MX Bikes dedicated server folder (the one with `mxbikes.exe` and `server.ini`).

## Install

1. Download `MXB-Server-Manager-<version>.zip` from [Releases](https://github.com/portylol/mxbikes-server-no-portforward/releases), **right-click it → Extract All…**, and open the extracted folder. (Optional: [check the download](#checking-a-download).)
2. Double-click **`Setup.exe`**. The setup wizard opens and walks you through everything:
   - checks MX Bikes is on Steam (what you play with);
   - lets you pick the server and manager folders;
   - downloads the MX Bikes beta from the official mx-bikes.com website and opens its installer (this copy runs the server);
   - a few settings (admin name, ports, Windows Firewall);
   - playit.gg or port forwarding, so players can join;
   - installs the manager and makes desktop and Start menu shortcuts.

   If Windows says *"Windows protected your PC"*, click **More info → Run anyway**. That shows for programs that aren't code-signed yet; code signing is being set up.
3. Open **MXB Server Manager** from the desktop. The control panel opens in its own window. If that window can't start, it opens in your browser at `http://127.0.0.1:8770` instead.
4. Click **Start** in the panel to run the server. The manager never starts the server by itself. Keep the manager running while people play. Closing the control panel window doesn't stop it: it keeps running in the tray (bottom-right, by the clock). Right-click the tray icon → **Quit manager** to close it.

**Settings → Windows & Background** lets you hide the manager's console window and the MX Bikes server window. Everything keeps working: use the Console tab to see the server's output and type commands. If the manager quits, the server window comes back so you can still close it.

To update, click **Update now** in Settings → Updates & About. Or download the new zip and run its `Setup.exe` again. Your settings, players, bans and stats are kept either way.

> To use the firewall features (blocking IPs at the Windows firewall), run the manager as administrator. Everything else works without it.

The panel only listens on `127.0.0.1`, so it can't be reached from other computers. Use the Discord bot if you need remote control.

## Letting players connect

There are two ways players get in. The Dashboard's **"How players reach your server"** panel shows which ones work for you.

- **The in-game server list**: the list always sends players to your home internet address on the game port (default 54212). That only works if the port is open on your router. **The manager opens it automatically** with UPnP (or NAT-PMP), which most home routers allow, so usually there's nothing to do. If the panel says your router refused, either turn on UPnP in the router's settings and click *Try again*, or forward UDP 54211–54212 to this PC. If your internet provider uses CG-NAT, neither is possible: use playit.
- **playit.gg tunnel (always works)**: create a UDP tunnel pointing at `127.0.0.1` and the manager's public port (default 54211). Players connect with the playit address. playit addresses never show up in the server list; that list always uses your home address.

## What your players need to do

On the Dashboard, open **Player join kit**, paste your playit address and save. Then send players the **join file** (`Join <server>.bat`) and the **message** it makes (both are buttons there). Players need:

- MX Bikes on Steam, up to date (same version as the server).
- Any custom tracks or bikes the server uses.
- To join with the playit address: close MX Bikes and double-click the join file. MX Bikes has no "join by address" button, so the file starts it from Steam with the official `-directconnect <ip>:<port>` option. They can also paste `-directconnect <ip>:<port>` into MX Bikes' Steam launch options by hand.
- If the Dashboard says the in-game server list works, players can simply click your server in the list. Nothing else is needed.

Direct connect can't send a server password, so leave the password empty if players join by playit address.

## Discord bot (optional)

1. Go to <https://discord.com/developers/applications> → **New Application** → **Bot** → **Reset Token** and copy the token.
2. In the manager: **Discord** tab → paste the token, set your **Server (guild) ID**, turn the bot on and save.
3. Use the **invite link** shown in the Discord tab to add the bot to your server.
4. Optional: in **Settings → Bot Permissions**, paste role IDs for **admins** and **moderators**. People with Discord's *Administrator* permission are always admins.
   - **Lock all commands to role IDs**: only people with one of these roles can use the bot at all (admins and moderators always can). Leave it empty so everyone can use the public commands. `/link` stays open to everyone.
   - **Each command**: turn single commands off (they disappear from Discord's `/` menu) or lock one to specific role IDs.
5. Add **log channels** (bot posts there) and/or **webhooks** (no bot needed). Tick which kinds of logs go to each one.

Commands include `/status`, `/players`, `/player`, `/link`, `/reportplayer`, `/warn`, `/unwarn`, `/kick`, `/tempban`, `/ban`, `/unban`, `/punishments`, `/say`, `/restart` and `/console`. Every command is logged with the Discord user who ran it.

### Linking Discord accounts

1. In your Discord the player types `/link` with their in-game name, race number or GUID.
2. They join the server (or leave and join again) within 5 minutes. Only the owner of a GUID can connect with it, so that proves it's them. A few seconds after they connect, chat says they're linked, the bot DMs them, and they get the **Linked role** if you set one.
3. `/unlink` in Discord removes it. Staff can unlink anyone with `/unlink player:<name>` or the button on the player card.

Staff can also link anyone by hand: open the player's card in the manager, click **Link Discord** and paste their Discord user ID (Developer Mode on → right-click the user → Copy User ID).

> There's no `!link` in game chat: the MX Bikes dedicated server doesn't pass players' chat to other programs, so the manager can't read commands typed in game.

**Settings → Account Linking** has the options:

- **Linked bans**: a banned linked player can't join the server at all. The bot DMs them the ban (who, why, how long, when it expires) and gives them the **Banned role** until it ends. If their DMs are closed, the bot mentions them in the fallback channel. Players who haven't linked still get the in-game notice (joined, message after 25 s, removed 5 s later).
- **DM warnings and kicks** to linked players.

For roles to work the bot needs **Manage Roles**, and its own role must be **above** the Linked and Banned roles (Server Settings → Roles). If you invited the bot before this version, invite it again with the link on the Discord tab.

**Settings → Messages** changes the DMs and chat messages, and **Settings → Player Card** picks what `/player` shows: to everyone, to staff only, or to nobody (for example, hide the GUID and punishments from normal members; moderators still see them).

Discord commands that take a player (`/kick`, `/warn`, `/ban`…) accept the player's name, race number (e.g. `22`) or GUID.

### Moderating Discord members

`/member warn`, `/member unwarn`, `/member tempban`, `/member ban` and `/member unban` take a Discord user instead of a rider. They follow the same on/off switches and role locks as `/warn`, `/ban` and so on.

- If the member has linked a rider, the rider gets the same punishment. A ban puts their GUID in the game's blacklist.
- If they haven't linked yet, the ban is remembered: the moment they link a rider, that rider is banned too.
- Nobody is ever kicked or banned from your Discord server. A banned member has **all their roles removed** (the manager remembers them) and gets the **Banned role**, and the bot DMs them who banned them, why and for how long. Unbanning gives every role back. This also happens when a linked rider is banned in game.
- Discord-only bans show on the Punishments tab, with an Unban button.

### Quick setup with the MXB Server Setup bot

The **MXB Server Setup** bot (a separate small bot: download it from <https://github.com/portylol/mxb-server-setup-bot/releases>) builds a full Discord server when the server owner runs `/setup` (**it deletes every existing channel and role first**, after a warning): Admin, Moderator, Bots, Whitelisted, Linked and Banned roles; welcome, rules and link-your-account channels; server status; community and voice channels; support, ban appeals and a tickets category; and staff channels for player reports and every log. It then posts a **setup code** in #manager-setup.

Paste the code in the **Discord** tab → **⚡ Quick setup** → **Use this setup code**. The server ID, roles, ticket/appeal/support/report channels and all log channels are filled in, and the ticket buttons are posted once the bot connects.

### Tickets, reports and ban appeals

In **Settings → Tickets & Reports**, paste the ID of a category for ticket channels, your appeal channel, a channel for the support buttons and a staff-only report channel. Save, then click **Post the ticket buttons**.

- **`/reportplayer`**: anyone picks a rider, says what happened and can add a Medal or YouTube clip link. The report appears in the report channel with the rider's history and buttons: **No action**, **Warn**, **Kick**, **Temp ban**, **Ban**. Staff give a reason, the rider is punished, the report is marked as handled, and the reporter gets a DM: *"Thanks for reporting … our staff decided: … Reason: …"* (change it in Settings → Messages). Each member can send 3 reports per 10 minutes. Reports are also listed on the Punishments tab.
- **Report a player** button (in the support channel): opens a private ticket with the same report card and buttons, so staff can ask the reporter questions first.

- **Appeal my ban** (in the appeal channel): banned members fill in a short form, and a private channel opens for them and your staff. Staff can click **Accept & unban**.
- **Someone linked my MX Bikes account**: a member names the rider that's really theirs. The ticket shows who it's linked to now, and staff can click **Remove that link** so the real owner can `/link` it.
- Click **Hide all other channels from the Banned role** so banned members can only see the appeal channel. Run it again after adding new channels.

The bot needs **Manage Channels** and **Manage Roles** for this. Re-invite it from the Discord tab if you added it before this version.

### Require Discord to play

Turn on **Settings → Account Linking → Require a linked Discord account to play** and paste your Discord invite. Players who aren't in your Discord, or haven't linked, are told how to do it in chat and removed after 30 seconds. Once they've used `/link` and joined again, they can play. If the bot is offline, nobody is removed for this.

The blacklist file and the bans log show the Discord ID next to every linked player.

To see every mod action in Discord, add a log channel on the **Discord** tab and tick **punishments** (and **commands** if you also want every command that was run).

**Keep your bot token secret.** It is stored only in `config.json` on your PC, and the web page never shows it after it's saved. If it leaks, reset it in the Discord developer portal.

## Whitelist-only mode

Add players to the whitelist from the Players tab or a player's card, then turn on **Settings → Whitelist Mode**. Players who aren't on the list are told in chat and removed. The manager also sets the whitelist file in `server.ini`; restart the server after turning the mode on or off.

**Whitelist by Discord role:** paste one or more role IDs in **Whitelisted Discord role IDs**. Anyone who has one of those roles in your Discord (and your mods and admins) can join once they've linked their account: they type `/link` in Discord, join the server, and they're in. They're added to the whitelist automatically and taken off again if they lose the role, leave your Discord or unlink. Roles are checked again every 5 minutes. Players you whitelisted by hand are never removed.

## Files

| File | What it is |
|---|---|
| `config.json` | Your settings (created on first run). Contains your bot token if you set one, so **don't share it**. |
| `players.json` | Player history, notes, warnings and bans. |
| `logs\` | Daily log files (each type can be turned off in Settings). |
| `backups\` | Automatic backups of server files the manager changes. |

## What it does on your PC

Everything below is in the source code in this repository; nothing is hidden or downloaded and run later.

**Internet connections**

| To | When | What is sent |
|---|---|---|
| `api.github.com` | When the control panel opens (switch: Settings → Updates & About → *Check for updates when the control panel opens*) and when you click Check for updates | Nothing about you or your server: it only reads the latest release's version number. |
| `github.com` (release download) | Only when you click **Update now** | Nothing. The download is checked against the release's `SHA256SUMS.txt` before anything is replaced; once releases are code-signed, a signed manager only accepts an update signed by the same publisher. |
| `discord.com`, `gateway.discord.gg` | Only if you turn the Discord bot on and give it your bot token | What the bot does for you: commands, log messages, DMs and roles in your own Discord server. |
| Your Discord webhook URLs | Only for the log types you give a webhook | The log lines of those types. |
| Your router (UPnP / NAT-PMP, inside your home network) | While the manager runs, if *Open the server ports on the router automatically* is on (default) | A request to forward the server's UDP ports; removed again when the manager closes. |
| `www.mx-bikes.com` | Setup only, when you click to download the MX Bikes server | Nothing: it downloads PiBoSo's official installer and opens it for you. |
| `github.com/playit-cloud` | Setup only, when you click to install playit | Nothing: it downloads playit's official installer and runs it only after Windows confirms its code signature. |

The control panel listens only on `127.0.0.1` (this PC). The traffic relay listens on the relay port for MX Bikes players, if the relay is on. There is no telemetry, no analytics and no account.

**Changes outside its own folder**

- **Windows Firewall**: the setup adds three *allow* rules named `MXB Server (…)` for the server ports, the game server and the manager, after Windows asks you for administrator permission. If you block an IP in the manager (running as administrator), it adds `MXBMGR Block <ip>` rules.
- **The game server's files**: `server.ini` (`blacklist=` / `whitelist=` lines), `blacklist.txt` and `whitelist.txt`, and it starts and stops the server. Backups go in `backups\`.
- **Shortcuts**: on the desktop and in the Start menu, if you choose them in the setup.
- **Registry**: only read: where Steam is installed (to find MX Bikes) and whether playit is installed. Nothing is written.
- **Administrator rights**: never needed to run. Windows asks only when you choose the firewall rules in the setup, *Run as administrator* in the manager, or Uninstall.
- Nothing starts with Windows, no service or driver is installed, and it doesn't touch your Steam game.

**Uninstalling**

Settings → Updates & About → **Uninstall…** removes the firewall rules (one administrator prompt), the router port openings and the shortcuts, puts bans back in the game's blacklist, closes the manager and shows its folder. Delete that folder yourself afterwards: it holds your settings and player data, so keep a copy if you might come back. Your MX Bikes server files aren't removed.

## Checking a download

Every release has a `SHA256SUMS.txt`. In PowerShell, in the folder with the zip:

```powershell
Get-FileHash .\MXB-Server-Manager-*.zip -Algorithm SHA256
```

The hash must match the line in `SHA256SUMS.txt`. Releases are built from the source by GitHub Actions (see `.github/workflows/release.yml`), and carry GitHub's build attestation: `gh attestation verify <zip> --repo portylol/mxbikes-server-no-portforward` shows which commit and workflow made it.

## Code signing policy

Releases are built from this repository by GitHub Actions (`.github/workflows/release.yml`) and, once approved by the SignPath Foundation, code-signed through it.

- Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).
- Committers and reviewers: [portylol](https://github.com/portylol) (Aidyn). Approver for each signed release: [portylol](https://github.com/portylol).
- Only programs built by the release workflow from this repository's source are signed. Third-party files (Microsoft's WebView2 DLLs) keep their own publisher's signature.

**Privacy:** apart from asking GitHub for the latest version number when the control panel opens (which sends nothing about you and can be switched off), this program doesn't transfer any information to other networked systems unless you set it up to (the Discord bot, webhooks) or click to (updates, downloads in the setup). The connections it makes, and what they carry, are listed under [What it does on your PC](#what-it-does-on-your-pc).

## Building from source

The manager source is in `src\`, the control panel in `www\` and the setup wizard in `setup\`. Run **`build.bat`** to build `MxbManager.exe` and `setup\Setup.exe`: it uses the C# compiler that ships with Windows, so nothing extra needs installing. The app window uses Microsoft's WebView2 (the Edge engine that comes with Windows 10/11): its three DLLs from the official `Microsoft.Web.WebView2` NuGet package are in `lib\` (their hashes are in `THIRD_PARTY_NOTICES.txt`), and `build.bat` copies them next to the exe. Run **`package.bat`** to make the release zip and `SHA256SUMS.txt` in `dist\` (it never includes your config, players, stats or logs). Releases are made the same way by GitHub Actions from a version tag.

## Notes and limits

- The "you are banned" screen the game shows on its own is built into MX Bikes and can't be changed. The manager shows its ban message in chat when a banned player rejoins, then removes them.
- In-game chat is only visible to riders on track, not while loading or in the pits.
- When the manager closes, active bans are written back to the game's `blacklist.txt` so banned players stay out while it isn't running.
