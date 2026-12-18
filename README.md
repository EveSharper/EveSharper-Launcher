# EveSharper Launcher

The EveSharper desktop launcher uses C# and Avalonia. On Windows x64 it sets up a world for EVE client **3724492** and static data export **3720952**, and connects to worlds other people host. The launcher UI also targets macOS and Linux; Local Play, world setup and EveConsole retail sign-in need the Windows x64 build for now.

## The simplest setup: a folder with the Sharper zip

1. Make an empty folder, for example `C:\EveSharper`.
2. Put Sharper's source zip in it: on Sharper's GitHub page choose **Code → Download ZIP** (for a branch, a tag or a commit), which gives a file such as `EveSharper-main.zip`. Leave it zipped.
3. Put `EveSharper.Launcher.exe` in the same folder and start it (or start it from anywhere and choose that folder under **Host a world**), then press **Install**.

The launcher finds the zip, checks it is Sharper's source (its Compose files, its Dockerfile and its tools project are there), unpacks it inside the install only (a zip with a path that leaves its folder, or with a link, is refused) and builds everything from it, with no download from GitHub. GitHub writes the commit a zip was made from as the zip's comment; the launcher records it and shows it, with the commit's date, in Settings, `source show` and `world status`, which name the zip as soon as it is in the folder, before anything is installed. The zip is your own chosen source. A folder holding anything else than the launcher and one Sharper zip, two zips, or a zip that is not Sharper's source, gets a message naming the files and the reason before anything is set up.

Already have the EVE client (build 3724492)? Put it in the same folder, at any depth, and it is not downloaded again: an unpacked client folder (the one holding `tq\start.ini`) is used where it is, with no copy or move, once Sharper's `check-dev-client` passes all its files; the client archive under any name is recognised by its size and SHA-256 and unpacked. A client of another build, one with missing or changed files, or an archive with other contents is named in one message, and nothing is downloaded until you replace or remove it. An EVE client elsewhere on this PC (your own EVE install, for example) is used where it is with `client use <folder>` or **Settings → Use a client folder…**, once `check-dev-client` passes it: the install folder records its full path, nothing is copied, a link or a folder holding the install folder is refused, removing the client only forgets it and keeps every file, and a chosen client that is gone is named instead of downloaded again.

To update, put the newer Sharper zip in the same folder (the older one may stay). The window offers it in Settings and the command line with `source update`; nothing changes until you accept it (**Update Sharper**, or `source update --apply`), and a failed update keeps the working version. When no newer zip is in the folder, a newer commit of Sharper's main is offered the same way (a GitHub check that fails offers nothing); accepting it makes the folder follow main from then on.

Before an accepted update replaces anything in a folder hosting a world, the launcher copies the world's database (`pg_dump`) into `world\before-update`, with the time and the Sharper it ran; only the latest copy is kept, and a copy that fails stops the update. Sharper brings a database forward when it opens it and an older Sharper refuses a newer one, so `world restore --confirm RESTORE` installs that Sharper again (its commit of main, or its zip, which must still be in the folder), restores the copy into a new database and drops the newer one. `world status` names the copy.

## How a world runs

A hosted world runs with **Docker Compose from Sharper's source**, the same stack `./sharper` drives on Linux. There are no server packages. **Install** does the whole setup in the folder selected under **Host a world**:

1. Checks Docker. If Docker Desktop is missing, the launcher asks before installing it with `winget` (administrator rights; Docker Desktop needs WSL 2 and may ask for a restart). A stopped Docker Desktop is started.
2. Fetches Sharper's source: the Sharper zip in the folder when it holds one (above), else by default Sharper's main (`rrfarmer/EveSharper`), its production release. A new install asks GitHub for main's newest commit, downloads that commit by its ID and builds nothing from it unless its files make exactly that commit's git tree; the install records the commit (`sharper-commit.json`) and keeps building from it. When main moves on, the window shows a Sharper update (title bar and Settings, with the installed commit's short ID and date) and the command line shows it with `source update`; only when the player accepts (Update Sharper, or `source update --apply`) does the launcher download and check the new commit and build the tools, and a hosted world's image, beside the installed ones, replacing them only when every build has passed, so a failed update keeps the working version. Host and players can compare the commit they run in Settings, `source show` or `world status`. You can choose another repository at a branch, tag or commit, or a local folder, with `source set ... --unreviewed`; the launcher then always names it as your choice, not Sharper's main, and `source set --main` goes back. Until that repository is public, choose a local folder (`source set --folder <path> --unreviewed`).
3. Installs the EVE client: about 86 GB free while it unpacks (the 33.2 GB download and the 52.5 GB client), 52.5 GB once installed. The launcher deletes the archive it downloaded once every file of it is unpacked; a repair downloads it again, checked part by part. Matching files and ZIPs in the folder or its `downloads` subfolder are reused, and an archive you put there yourself is never deleted. The static data export it downloads goes once the static cache is built.
4. Builds Sharper's image for the world (a build that could not reach the image registry or a package feed, such as a dropped lookup of mcr.microsoft.com, is tried once more), and builds Sharper's tools on this PC from the same source with a pinned .NET SDK (10.0.405). The SDK archive stays in `downloads`; before every build it is checked against its SHA-256 and the unpacked SDK against the archive, and an SDK that differs is unpacked again. The tools run with the .NET runtime the launcher carries. The world folder (database password, TLS key), saved passwords, the SDK and a moved world's database dump are open to your Windows user alone, also when the install folder is shared with other users.
5. Builds the static cache natively from the client and the static data export, or uses a `static.evescache` you copy in (`cache import`).
6. Runs Sharper's `world-setup`, prepares the database (a Docker volume) and points the client at 127.0.0.1 with Sharper's `configure-client`.

Steps that do not need each other run side by side: while the client downloads and unpacks (the longest step, mostly bound by archive.org), the launcher builds Sharper's tools and image and downloads the static data export; the static cache is built once the client and the tools are ready, and the world is set up once the image and the static cache are, beside `configure-client`. The free space all steps need (the client, the static data export and the .NET SDK) is checked before any starts, and a step that fails stops the others and is the one reason shown. The window shows one row per step, in a fixed order, for as long as the install runs: waiting, running with its progress (for example `Downloading EVE Online - 3724492.zip · 0,15 of 33,19 GB · 9,5 MB/s · 57 min left`), done with its time, or failed with its reason; a failed install keeps its rows until the next action. On the command line each step says when it starts and ends, with its time or reason, and the running steps' texts share one line. Every step is timed: an install ends with a table of each step's start, duration and outcome in `logs\tools.log`, and `prepare` prints it, also when the install fails.

The window and the command line show each step in the launcher's words. What the programs print (Docker, winget, the .NET SDK, Sharper's tools and the EVE client's own Python during the static cache build) goes to `logs\tools.log` in the install folder, open to your Windows user alone and at most two files of 2 MB (`tools.log`, `tools.1.log`); a failed step shows the program's last lines and names that file.

**Play** starts the world and opens EVE with Sharper's `start-client`, which runs the client in its own Windows AppContainer with no capabilities, in a job that ends every process it started, and relays the client's ports on 127.0.0.1 to the world published on 127.0.0.2. Before every start the launcher reads `start-client --dry-run` and refuses a plan that is not isolated (an older Sharper source) or that forwards anywhere but this world. Before the first client it runs `configure-client` and `check-dev-client`; a client an earlier launcher changed is put back with `restore-client` first. The first start grants the container read on the client folder, which takes a while once. Every start-client runs in a job that ends with the launcher, so a launcher that is force-closed or crashes takes its start-clients and their EVE clients with it; the next start-client from the folder takes back the permissions they gave. A `start-client` that has not said its client started within 10 minutes is stopped, and Play says so instead of waiting on. **Stop** ends the world; its database volume stays.

**Launch another client** runs `start-client` once more, one per client, each in a console of its own. Each client keeps a settings profile of its own (window layout, overview, keys): the first uses `EveSharper`, a later one `EveSharper-2`, `EveSharper-3` and so on, the names the released launcher gave them, through `start-client --profile`; a Sharper without `--profile` refuses the second client instead of sharing the first one's settings. The first `start-client` from a client folder holds the relay and starts every client from that folder in the same AppContainer; a later one joins its relay. The first one stays after its own client closes while the others run, so the launcher counts a client as closed when `start-client` says it exited, and ends the set when the last `start-client` ends. Closing the launcher window, **Stop**, or Ctrl+C on a `play` or `connect` command first asks each client window to close, then sends Ctrl+Break to that command's `start-client` through a small helper (the launcher run with `--ctrl-break <process>`); Ctrl+Break to the first `start-client` closes every client from the folder, also those another launcher window or command opened, which then show why their client closed. A `start-client` that has not ended a minute later is killed, and its job ends its clients. The PC plays one world at a time from one client folder: a start for another world, from another client folder, or while another Windows user's `start-client` holds the ports is refused, and the launcher shows Sharper's reason as it is. This needs Sharper's `multi-client` change to `start-client`; an older one refuses the second start because the relay ports are busy.

On first open, a folder an earlier launcher used gets back the folder permissions that launcher gave its own client container, and that container's profile is deleted. The client's files must sit in a `client` folder inside the install folder, not loose beside the world: `start-client` gives the client read on its whole folder.

An install folder the earlier package-based launcher made is converted in place on the first start, and its world moves into the new Compose world when you host there; see [Installs from the earlier launcher](#installs-from-the-earlier-launcher).

## Accounts

**Accounts → Create** sets a local EVE login and password; Windows protects the saved password for its current user. Character import needs Sharper's `import-transfer` command and the per-account character list a roster command; the launcher says so plainly while Sharper lacks them.

## Sharing and connecting

**Settings → Hosted → Allow other players on my home network** sets the world up as a remote world that publishes only its player port (26000); this PC then plays through the same player connection as everyone else. The setting shows how the world is set up, also when the command line set it up; **Play** runs world setup again only after you change it here. With **Encrypt player connections**, select a PEM certificate and key, or leave both unset and Sharper generates one. Neither the launcher nor Sharper creates firewall rules.

**Connect to a server** installs EVE and Sharper's tools and takes the host's address and port (default 26000) or an `evesharper://` link. **Require TLS** is on by default; a link's pin is checked against the server's key. Connect needs no Docker: the tools are built from Sharper's source with the pinned SDK, and the client starts with `start-client --remote`, which carries chat, the game, images and the gateway through the host's player port. While clients run from a Connect folder, a `connect` from another launcher window or command line to the same server opens one more client; other actions on that folder are refused until EVE closes.

**Market presets and agent portraits** are not available with Compose worlds yet; the window shows them disabled.

**Settings → Remove installation** removes the client (after `start-client --revoke` takes back the client folder's grant), the server setup (source, tools, the SDK that built them, image) and/or the world data (database volume, world folder, accounts) after you type **REMOVE**. Files go to the Recycle Bin; downloaded archives stay.

## Command line

Every action is also a command. The launcher is a window app: from PowerShell use `EveSharper.Launcher.exe <command> | Out-Host` to wait and see the exit code, and Ctrl+C still reaches the command; cmd scripts and Git Bash wait on their own. Progress goes to standard error, results to standard output. Exit codes: 0 done, 1 failed, 2 usage error.

```
EveSharper.Launcher [--folder <install folder>] [--support-zip <player-support.zip>] <command>

  prepare [world options] [--install-docker] [--static-cache <file>] [--sde <zip>]
  docker status | start | install
  source show | fetch | set --main
  source update [--apply]
  source set --github <owner/repo[@ref]> --unreviewed | set --folder <path> --unreviewed
  image build
  tools build
  cache build [--sde <zip>] [--client <folder>] | import <file>
  client install [--source <url|file>] | use <folder> | configure [--remote] | restore | revoke
  world setup [world options] | start | stop | status | logs [--lines <n>]
  world remove [--data] --confirm REMOVE
  account list | create <login> | import <login> <snapshot.json>
  play [-- <client arguments>]
  connect <host> [--port <n>] [--tls on|off] | connect --link <evesharper://...>
  settings show | set <key> <value>
  remove [--client] [--server] [--data] --confirm REMOVE

world options: [--mode local|remote-tls|remote-plaintext] [--listen <ip>] [--address <host>] [--port <n>]
               [--cert-file <pem> --key-file <pem>]   (default: local on 127.0.0.2)
               a shared world listens on this PC's network address (--listen, default: --address when it is
               one, else this PC's only one), never on 0.0.0.0 or 127.0.0.1 at the ports this PC's client needs
```

`account create` reads the password from `EVESHARPER_EVE_PASSWORD`. The install folder defaults to the launcher's own folder when it holds a Sharper zip, else to the one the window uses. `play` and `connect` wait until the game closes.

## Installs from the earlier launcher

An install folder the earlier launcher made (with its own PostgreSQL world) is converted on the first start of this launcher, in place: the folder, its name and the EVE client stay where they are and nothing is copied or moved. The account list and every saved password are kept (the first account's password from `login.dat` is saved where this launcher reads it, the world owner's password in `owner.dat`), and every old file stays, the world's database included; `earlier-world.json` records the kept database. The static cache the earlier launcher built (`cache\<version>\static.evescache`, the newest when there are several) is copied into the world at the first world setup when the world has none, as `cache import` would, so no new one is built. The earlier launcher's container permissions on the client are then taken back and its container profile deleted; only the container whose SID derives from this folder's name is touched. A conversion that cannot finish (for example `login.dat` protected for another Windows user) takes back what it wrote, leaves the old records as they were and says why.

When you host in that folder, world setup moves the old world into the new Docker Compose world before Sharper first starts on it: every account, character, asset and setting it held, and the players' portraits. The old database server is started from its own programs, as the earlier launcher ran it (its PostgreSQL on this PC, or its own Docker container), only to be copied: `pg_dump` copies its database and `pg_restore` restores it into the new world's database, both from the PostgreSQL image Sharper's `compose.yaml` uses, so nothing new is downloaded. A database newer than that image is refused before anything is copied. Sharper's `prepare-store` then brings the moved world up to this Sharper with its own migrations (a store from before Sharper squashed its migrations goes through `rebase-migrations` first). `earlier-world.json` records the move. The old files (`pgdata`, `player.store`, `login.dat`, or the old container and its volume) stay where they are until you remove them. A move that fails takes the new world's copy back, leaves the new world empty and the old one as it was, and says why; setting up the world again tries again.

## Launcher updates

The Windows launcher checks for a newer stable `launcher-vX.Y.Z` release on startup, verifies the GitHub asset checksum and tests the new executable; the next start uses it. The channel is pinned in `App/launcher-channel.json`. [Download the latest launcher](https://github.com/EveSharper/EveSharper-Launcher/releases/latest/download/EveSharper.Launcher.exe)

## Run from source and checks

```powershell
dotnet run --project App/EveSharper.Launcher.csproj
dotnet run --project checks -c Release     # updates, Docker, source, Compose, tools build, start-client plans, client sets and their stop (a fake multi-client start-client), old-container cleanup, removal (fakes: no Docker, SDK or game)
dotnet run --project ui-checks -c Release  # close-and-reopen preference checks with disposable profiles
```

`checks` also converts synthetic installs in the earlier launcher's exact file layout (kept fields, a failed conversion changes nothing, a second start converts nothing, only the old container's grants go).

A plain `dotnet build` or `dotnet run` of the launcher has no player support archive (the .NET runtime that runs Sharper's tools), so any command that needs it stops with "This launcher build is missing its player support archive". Manual and end-to-end tests use the executable `tools/build-launcher.py` writes (below), which embeds the archive. To test a plain build instead, make the archive once with `python tools/player-support.py <unpacked .NET and ASP.NET Core runtime folder> player-support.zip` and pass `--support-zip player-support.zip` to every command, or build with `dotnet build App/EveSharper.Launcher.csproj -c Release -p:PlayerSupportZip=<full path to player-support.zip>`.

## Build and publish the player download

On Windows x64 with the .NET 8 SDK and Python 3.12 (the output directory must be new):

```powershell
python tools/build-launcher.py --output artifacts/download
```

To publish, push a tag such as `launcher-v1.0.0`; GitHub publishes the EXE and its SHA-256 checksum. Publish versions in ascending order.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492) The launcher downloads them from both of archive.org's data nodes for the item at once, as the item's metadata names them, over 8 connections each; a connection takes the next part when it has finished one, so the faster node sends more, and the plain archive.org address is used when the metadata cannot be read. The client also comes from a third archive.org data node, `dn711207.ca.archive.org`, which the metadata does not name; it is listed under `extraNodes` in `App/client-archive.json`, and in a measurement on 2026-12-18 the three nodes together sent 57 MB/s against 35 MB/s from the two. It is used only when it is healthy: at the start its answer must give the client's size and the ETag the two named nodes give, or it is left out for that download without a word. During the download it fails over like the named nodes: when it fails a part 8 times, or sends a part of a 256 MB chunk that does not match its pinned checksum, it is left and its parts go to the two named nodes, and the download goes on. It shows the gigabytes done, the speed and the time left. A stopped download, even after a crash or a restart, continues from what is on disk, including a partial download an earlier launcher left behind, and the finished file must match its pinned SHA-256; a part that changed on disk is downloaded again. `dotnet run --project checks -c Release -- live-download <empty folder> <connections per server> <seconds> [one-node|named-nodes]` measures the real download, naming what each server sent (`one-node` stays on the one server archive.org redirects to, `named-nodes` leaves out the third node), and deletes what it wrote.

The client archive is defined by its pinned size and SHA-256, so any source is acceptable when the result matches: the sources in `App/client-archive.json` (archive.org), tried in order, and a URL or file the player gives with `client install --source <url|file>` (a URL is tried first). A data node that fails a part 8 times is left for the other, and a source with no node left for the next source. With the pinned list of SHA-256 checksums per 256 MB chunk, each chunk is checked as soon as it is in, and a damaged chunk is downloaded again, from the next source. Fill that list once from a verified copy of the archive with `python tools/client-chunks.py "<EVE Online - 3724492.zip>"`, which refuses a file of another size or SHA-256; while it is empty, the whole file is checked at the end.
