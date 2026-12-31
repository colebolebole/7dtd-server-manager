# 7 Days to Die Server Manager

A Windows app for running a 7 Days to Die dedicated server. It is a single small `.exe` that works with the .NET Framework already in Windows 10 and 11.

![Overview tab](docs/overview.png)

## Features

- **Overview:** start, stop and restart the server, see its status, and get warnings about common problems. Send messages, change the time of day or call an airdrop.
- **Console:** follow the live log without the shader noise, and send commands.
- **Players:** kick, ban and unban players.
- **Admins:** add and remove admins by Steam ID or profile link, with the server running or stopped.
- **Map:** see the whole world with roads, buildings, traders, players and land claims, follow players live, and save it as an image up to 12288 pixels wide.
- **Worlds:** create worlds from a seed while the server keeps running, switch the server between them, and rename, export, import or delete them.
- **Settings:** search and edit everything in `serverconfig.xml`. Your comments and layout are kept, and a copy is saved before each change.
- **Mods:** turn mods on or off, or install them from a zip.
- **Backups:** back up and restore saved games, and update the server through Steam without losing your settings.
- **Automation:** restart after a crash, restart daily with a warning to players, and back up on a schedule.

![Map tab in Live mode](docs/map.png)

![Players tab](docs/players.png)

![Admins tab](docs/admins.png)

## The map

The map is drawn from the world's own files, so it covers everything from the start, explored or not. It shows the world as it was generated, not what players have built. It works with Navezgane, the worlds that come with the game, and random ones.

**Live** updates it about every 2 seconds while the Map tab is open. It adds the game time, player trails, zombies, vehicles, airdrops and dropped backpacks, and can keep one player in view. The game only lists creatures and vehicles in areas that are loaded, which usually means near players. Each update adds lines to the server's log.

**Save image** writes a PNG or JPEG of the whole map or just the part on screen, from 2048 to 12288 pixels, using the colors and layers you have chosen. Players and claims are left out unless you tick them, so you can share a map without giving away where people live. The largest size needs about 1.3 GB of free memory while it saves.

![A saved image of Navezgane](docs/navezgane.jpg)

## Worlds

![Worlds tab](docs/worlds.png)

**Create world** starts a second, hidden copy of the server program with its own ports, settings and data folder, because the game can only generate a world while a server starts. It closes as soon as the world is ready, and your real server and its settings are not touched. In testing, the smallest size took about a minute on a fast PC. Expect several minutes for large worlds or slower PCs.

You choose the seed, size and name. The game's other generation options, such as towns and rivers, cannot be set for a dedicated server. The smallest size needs about 4 GB of free memory and the largest about 6 GB. The app warns you if there is less.

**Use on server** writes the world and saved game name to `serverconfig.xml`, after saving a copy, and offers to restart. You can continue one of the world's saved games or type a new name to start over. Your previous world and its saved games stay, so you can switch back.

**Delete** moves a world to the Recycle Bin, and keeps its saved games unless you tick them too. Worlds that come with the game, and the world in use, cannot be deleted.

## Install

1. Download `ServerManager.exe` from the [latest release](https://github.com/colebolebole/7dtd-server-manager/releases/latest).
2. Make a folder named `ServerManager` inside your server's folder and put `ServerManager.exe` in it.
3. Run it on the PC that hosts the server. Windows may warn you because the app isn't signed.

The app looks for the server in the folder above its own. If it can't find one, it asks you to pick `7DaysToDieServer.exe`.

## Good to know

- Automation runs only while the app is open. Closing the app does not stop the server.
- You can open the app from another PC through a network share, but only to read logs and change settings.
- Leave `TelnetEnabled` on. The app uses it to send commands, and only connects from the same PC. It does not need a Telnet password.
- Backups cover every saved game in the server's data folder. If you also play on that PC under the same Windows account, that includes your single-player games.
- Restoring a backup keeps the games it replaces in a renamed folder.

### If Epic refuses the server

The server can close at startup with `NoLoginTicket` or `Failed creating DeviceId` in its log when Epic Online Services refuses its sign-in. **Run without Epic** on the Overview tab gets around this.

It also turns off Easy Anti-Cheat and limits the server to Steam players. Set a server password first, and switch Epic back on when it works again.

## Build it yourself

Run this in the repository folder. It uses the C# compiler that comes with Windows.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## Testing status

The app was written for V3.5.0. Creating and switching worlds, adding and removing admins, starting, saving, stopping, and the commands behind the player list and Live map have been tested with the real server program. Kicking, banning and updating through Steam have only been tested with a stand-in, or not at all. Make a backup before you rely on it.

To run the tests, point `-ConfigFrom` at a real server folder. It is only read from, to copy its config files.

```powershell
$work = "$env:TEMP\7dtd-manager-test"
powershell -ExecutionPolicy Bypass -File .\tests\setup-fake.ps1 -Work $work -ConfigFrom "C:\path\to\server"
& "$work\CoreTests.exe" "$work\server" $work
& "$work\MapTests.exe" test "$work\server" $work
& "$work\WorldTests.exe" test "$work\server" $work
```

The window test opens the app and clicks through it. Use a new `-Work` folder and run `setup-fake.ps1` again first:

```powershell
$work = "$env:TEMP\7dtd-manager-uitest"
powershell -ExecutionPolicy Bypass -File .\tests\setup-fake.ps1 -Work $work -ConfigFrom "C:\path\to\server"
powershell -ExecutionPolicy Bypass -File .\tests\ui-test.ps1 -Work $work
```

## Code layout

| Path | Contents |
|---|---|
| `src/Core.cs` | Server control, config, mods and backups |
| `src/Map.cs` | Reading worlds, drawing the map and saving images |
| `src/MapTab.cs` | Map tab and Live mode |
| `src/Worlds.cs` | Creating and managing worlds |
| `src/WorldsTab.cs` | Worlds tab |
| `src/AdminsTab.cs` | Admins tab |
| `src/App.cs` | Window behavior and automation |
| `src/MainWindow.xaml` | Window layout |
| `tests/` | Stand-in server and tests |

This is an unofficial tool, not affiliated with The Fun Pimps.

## License

[MIT](LICENSE)
