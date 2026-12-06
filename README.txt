# MXB Server Manager

Made by **Aidyn** · [Discord server](https://discord.gg/vu7sV8kNUc) · [GitHub](https://github.com/portylol/mxbikes-server-no-portforward) · Suggestions and bug reports: hvhh121411@gmail.com

A free control panel for an **MX Bikes dedicated server** on Windows. It runs next to your server and gives you:

- **Dashboard and live console**: start, stop and restart the server, send console commands and see the server output live.
- **Players**: who's online, full player history, name changes and private notes. Each player has a card showing their sessions, traffic and punishments.
- **Punishments**: warn, kick, temp ban, permanent ban and unban, each with a reason and the admin's name.
  - Warnings count up to a limit, then punish automatically.
  - Banned players who try to rejoin are shown the reason, who banned them and when it expires, then removed (30 seconds after joining by default).
  - **Whitelist-only mode**: only players on your whitelist can stay on the server.
- **Race stats**: fastest lap per track (with the bike), wins, podiums and every race result, on each player's card. There are also track leaderboards.
- **Discord bot (optional)**: slash commands to manage players from Discord, plus log channels.
  - **Account linking**: players connect their Discord account to their game account. Banned linked players are refused at the door and get a Discord DM saying who banned them, why and for how long, plus a Banned role.
  - Lock or turn off each command on its own, change what the bot says, and choose what `/player` shows to normal members.
- **Webhook logging (optional)**: send different kinds of logs (joins, chat, punishments, races, alerts…) to different channels.
- **Network**: an optional relay port with per-connection traffic, IP blocking, and playit.gg tunnel status.
- **Logging you control**: turn each log type on or off and clear stored data per type from Settings.
- **Its own app window** with Discord-style settings. The manager console and the game server window can both run in the background (tray icon).
- **Update check**: Settings → Updates & About (or the footer) checks GitHub for a newer version.

Everything is configured from the control panel. Nothing is tied to one person or one PC.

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
3. Open **MXB Server Manager** from the desktop. The control panel opens in its own window. If that window can't start, it opens in your browser at `http://127.0.0.1:8770` instead.
4. Click **Start** in the panel to run the server. The manager never starts the server by itself. Keep the manager running while people play. Closing the control panel window doesn't stop it: it keeps running in the tray (bottom-right, by the clock). Right-click the tray icon → **Quit manager** to close it.

**Settings → Windows & Background** lets you hide the manager's console window and the MX Bikes server window. Everything keeps working: use the Console tab to see the server's output and type commands. If the manager quits, the server window comes back so you can still close it.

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
4. Optional: in **Settings → Bot Permissions**, paste role IDs for **admins** and **moderators**. People with Discord's *Administrator* permission are always admins.
   - **Lock all commands to role IDs**: only people with one of these roles can use the bot at all (admins and moderators always can). Leave it empty so everyone can use the public commands. `/link` stays open to everyone.
   - **Each command**: turn single commands off (they disappear from Discord's `/` menu) or lock one to specific role IDs.
5. Add **log channels** (bot posts there) and/or **webhooks** (no bot needed). Tick which kinds of logs go to each one.

Commands include `/status`, `/players`, `/player`, `/leaderboard`, `/results`, `/warn`, `/unwarn`, `/kick`, `/tempban`, `/ban`, `/unban`, `/punishments`, `/say`, `/restart` and `/console`. Every command is logged with the Discord user who ran it.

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
| `stats.json` | Imported race results. |
| `logs\` | Daily log files (each type can be turned off in Settings). |
| `backups\` | Automatic backups of server files the manager changes. |

## Building from source

The manager source is in `src\`; the setup wizard and launcher are in `setup\`. Run **`build.bat`** to build all three exes. It uses the C# compiler that ships with Windows, so nothing extra needs installing. The app window uses Microsoft's WebView2 (the Edge engine that comes with Windows 10/11): its three DLLs from the official `Microsoft.Web.WebView2` NuGet package are in `lib\`, and `build.bat` copies them next to the exe. Run **`package.bat`** to make the release zip in `dist\` (it never includes your config, players, stats or logs).

## Notes and limits

- The "you are banned" screen the game shows on its own is built into MX Bikes and can't be changed. The manager shows its ban message in chat when a banned player rejoins, then removes them.
- In-game chat is only visible to riders on track, not while loading or in the pits.
- When the manager closes, active bans are written back to the game's `blacklist.txt` so banned players stay out while it isn't running.
