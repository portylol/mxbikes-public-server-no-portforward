# MXB Server Manager

A free web control panel for an **MX Bikes dedicated server** on Windows. It runs next to your server and gives you:

- **Dashboard and live console**: start, stop and restart the server, send console commands and see chat live.
- **Players**: who's online, full player history, name changes and private notes. Each player has a card showing their sessions, traffic and punishments.
- **Punishments**: warn, kick, temp ban, permanent ban and unban, each with a reason and the admin's name.
  - Warnings count up to a limit, then punish automatically.
  - Banned players who try to rejoin are shown the reason, who banned them and when it expires, then removed.
- **Race stats**: fastest lap per track (with the bike), wins, podiums and every race result, on each player's card. There are also track leaderboards.
- **Discord bot (optional)**: slash commands to manage players from Discord, plus log channels.
- **Webhook logging (optional)**: send different kinds of logs (joins, chat, punishments, races, alerts…) to different channels.
- **Network**: an optional relay port with per-connection traffic, IP blocking, and playit.gg tunnel status.
- **Logging you control**: turn each log type on or off and clear stored data per type from Settings.

Everything is configured from the web page. Nothing is tied to one person or one PC.

---

## Requirements

- Windows 10 or 11 (uses .NET Framework 4.8, which is already part of Windows).
- An MX Bikes dedicated server folder (the one with `mxbikes.exe` and `server.ini`).

## Install

1. Download the zip, **right-click it → Extract All…**, and open the extracted folder.
2. Double-click **`Install.bat`**. The setup wizard opens and walks you through everything:
   - checks MX Bikes is on Steam (what you play with);
   - lets you pick the server and manager folders;
   - downloads the MX Bikes beta from the official mx-bikes.com website and opens its installer (this copy runs the server);
   - a few settings (admin name, ports, Windows Firewall);
   - playit.gg or port forwarding, so players can join;
   - installs the manager and makes desktop and Start menu shortcuts.
   
   If Windows says *"Windows protected your PC"*, click **More info → Run anyway**. That shows for any free program that isn't code-signed.
3. Open **MXB Server Manager** from the desktop. The panel opens in your browser at `http://127.0.0.1:8770`.
4. Click **Start** in the panel to run the server. The manager never starts the server by itself. Keep the manager window open while people play.

To update, download the new zip and run `Install.bat` again. Your settings, players, bans and stats are kept.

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

## Race stats

The manager turns on the game's results export (`[results] export=xml` in `server.ini`) the first time it runs. **Restart the server once** after that. From then on, every finished session (practice, qualifying, race) is imported automatically. You'll see:

- each player's fastest lap per track and the bike they used;
- races, wins, podiums, best and average finish;
- full results history;
- track leaderboards (Results tab).

## Discord bot (optional)

1. Go to <https://discord.com/developers/applications> → **New Application** → **Bot** → **Reset Token** and copy the token.
2. In the manager: **Discord** tab → paste the token, set your **Server (guild) ID**, turn the bot on and save.
3. Use the **invite link** shown in the Discord tab to add the bot to your server.
4. Optional: paste role IDs for **admins** and **moderators**. People with Discord's *Administrator* permission are always admins.
5. Add **log channels** (bot posts there) and/or **webhooks** (no bot needed). Tick which kinds of logs go to each one.

Commands include `/status`, `/players`, `/player`, `/leaderboard`, `/results`, `/warn`, `/unwarn`, `/kick`, `/tempban`, `/ban`, `/unban`, `/punishments`, `/say`, `/restart` and `/console`. Every command is logged with the Discord user who ran it.

**Keep your bot token secret.** It is stored only in `config.json` on your PC, and the web page never shows it after it's saved. If it leaks, reset it in the Discord developer portal.

## Files

| File | What it is |
|---|---|
| `config.json` | Your settings (created on first run). Contains your bot token if you set one, so **don't share it**. |
| `players.json` | Player history, notes, warnings and bans. |
| `stats.json` | Imported race results. |
| `logs\` | Daily log files (each type can be turned off in Settings). |
| `backups\` | Automatic backups of server files the manager changes. |

## Building from source

The manager source is in `src\`; the setup wizard and launcher are in `setup\`. Run **`build.bat`** to build all three exes. It uses the C# compiler that ships with Windows, so nothing extra needs installing. Run **`package.bat`** to make the release zip in `dist\` (it never includes your config, players, stats or logs).

## Notes and limits

- The "you are banned" screen the game shows on its own is built into MX Bikes and can't be changed. The manager shows its ban message in chat when a banned player rejoins, then removes them.
- In-game chat is only visible to riders on track, not while loading or in the pits.
- When the manager closes, active bans are written back to the game's `blacklist.txt` so banned players stay out while it isn't running.
