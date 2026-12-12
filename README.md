# EveSharper Launcher

The EveSharper desktop launcher uses C# and Avalonia. On Windows x64 it sets up a world for EVE client **3724492** and static data export **3720952**, and connects to worlds other people host. The launcher UI also targets macOS and Linux; Local Play, world setup and EveConsole retail sign-in need the Windows x64 build for now.

## How a world runs

A hosted world runs with **Docker Compose from Sharper's source**, the same stack `./sharper` drives on Linux. There are no server packages. **Install** does the whole setup in the folder selected under **Host a world**:

1. Checks Docker. If Docker Desktop is missing, the launcher asks before installing it with `winget` (administrator rights; Docker Desktop needs WSL 2 and may ask for a restart). A stopped Docker Desktop is started.
2. Fetches Sharper's source: by default `main` of `rrfarmer/EveSharper` from GitHub, or another repository and branch, or a local folder. Until that repository is public, choose a local folder (`source set --folder`).
3. Installs the EVE client (33.2 GB download, 52.5 GB to extract; matching files and ZIPs in the folder or its `downloads` subfolder are reused).
4. Builds Sharper's image and copies Sharper's tools out of it; they run on Windows with the .NET runtime the launcher carries.
5. Builds the static cache natively from the client and the static data export, or uses a `static.evescache` you copy in (`cache import`).
6. Runs Sharper's `world-setup`, prepares the database (a Docker volume) and points the client at the world with Sharper's `configure-client`.

**Play** starts the world and opens EVE inside the launcher's Windows isolation, using the plan from Sharper's `start-client --dry-run`. The game reaches the launcher's relay at 127.0.0.1, which forwards to the world published on 127.0.0.2. **Launch another client** opens another window with its own settings profile. **Stop** ends the world; its database volume stays.

Worlds made by the earlier package-based launcher are not converted: the launcher refuses such a folder and keeps its files.

## Accounts

**Accounts → Create** sets a local EVE login and password; Windows protects the saved password for its current user. Character import needs Sharper's `import-transfer` command and the per-account character list a roster command; the launcher says so plainly while Sharper lacks them.

## Sharing and connecting

**Settings → Hosted → Allow other players on my home network** sets the world up as a remote world that publishes only its player port (26000); this PC then plays through the same player connection as everyone else. With **Encrypt player connections**, select a PEM certificate and key, or leave both unset and Sharper generates one. Neither the launcher nor Sharper creates firewall rules.

**Connect to a server** installs EVE and takes the host's address and port (default 26000) or an `evesharper://` link. **Require TLS** is on by default. Connect needs no Docker: the launcher writes the client's two connection files itself, with the same values as Sharper's `configure-client`.

**Market presets and agent portraits** are not available with Compose worlds yet; the window shows them disabled.

**Settings → Remove installation** removes the client, the server setup (source, tools, image) and/or the world data (database volume, world folder, accounts) after you type **REMOVE**. Files go to the Recycle Bin; downloaded archives stay.

## Command line

Every action is also a command. The launcher is a window app: from PowerShell use `EveSharper.Launcher.exe <command> | Out-Host` to wait and see the exit code; cmd scripts and Git Bash wait on their own. Progress goes to standard error, results to standard output. Exit codes: 0 done, 1 failed, 2 usage error.

```
EveSharper.Launcher [--folder <install folder>] [--support-zip <player-support.zip>] <command>

  prepare [world options] [--install-docker] [--static-cache <file>] [--sde <zip>]
  docker status | start | install
  source show | set --github <owner/repo[@ref]> | set --folder <path> | fetch
  image build
  tools extract
  cache build [--sde <zip>] [--client <folder>] | import <file>
  client install | configure
  world setup [world options] | start | stop | status | logs [--lines <n>]
  world remove [--data] --confirm REMOVE
  account list | create <login> | import <login> <snapshot.json>
  play [-- <client arguments>]
  connect <host> [--port <n>] [--tls on|off] | connect --link <evesharper://...>
  settings show | set <key> <value>
  remove [--client] [--server] [--data] --confirm REMOVE

world options: [--mode local|remote-tls|remote-plaintext] [--listen <ip>] [--address <host>] [--port <n>]
               [--cert-file <pem> --key-file <pem>]   (default: local on 127.0.0.2)
```

`account create` reads the password from `EVESHARPER_EVE_PASSWORD`. The install folder defaults to the one the window uses. `play` and `connect` wait until the game closes.

## Launcher updates

The Windows launcher checks for a newer stable `launcher-vX.Y.Z` release on startup, verifies the GitHub asset checksum and tests the new executable; the next start uses it. The channel is pinned in `App/launcher-channel.json`. [Download the latest launcher](https://github.com/EveSharper/EveSharper-Launcher/releases/latest/download/EveSharper.Launcher.exe)

## Run from source and checks

```powershell
dotnet run --project App/EveSharper.Launcher.csproj
dotnet run --project checks -c Release     # updates, client settings, transport, Docker, source, Compose, launch plan, removal (fakes, no Docker)
dotnet run --project ui-checks -c Release  # close-and-reopen preference checks with disposable profiles
```

## Build and publish the player download

On Windows x64 with the .NET 8 SDK and Python 3.12 (the output directory must be new):

```powershell
python tools/build-launcher.py --output artifacts/download
```

To publish, push a tag such as `launcher-v1.0.0`; GitHub publishes the EXE and its SHA-256 checksum. Publish versions in ascending order.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492)
