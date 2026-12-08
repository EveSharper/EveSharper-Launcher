# EveSharper Launcher

The EveSharper desktop launcher uses C# and Avalonia. On Windows x64 it sets up a local world for EVE client **3724492** and static data export **3720952**. The launcher UI also targets macOS and Linux. Local Play, world setup and EveConsole retail sign-in require the Windows x64 build for now. Saved character files can be opened for preview on the other platforms.

## Set up and play

1. Download and double-click **EveSharper.Launcher.exe** for Windows x64. The executable runs on its own. [Download the latest launcher](https://github.com/EveSharper/EveSharper-Launcher/releases/latest/download/EveSharper.Launcher.exe)
2. Select **Install**, pick an empty world folder and confirm. The launcher gets the signed server from the public release channel and the client and static data from Archive.org. The client ZIP is 33.2 GB and the extracted client is 52.5 GB. Allow additional space for the database, game data and temporary files. If you already have the ZIPs, expand **Use existing downloads or add portraits** to select their folder.
3. Setup verifies both archives, prepares a dedicated client, builds the static cache and creates a persistent PostgreSQL world with its own local login. The packaged launcher includes PostgreSQL and .NET. Optional portraits can be supplied as a ZIP of `characterID_size.jpg` files.
4. Open **Login details** for your local `pilot` account. Press **Play** to start Sharper and EVE. With the local plaintext package, Windows isolates the game and a small relay. The relay can connect only to Sharper’s six services on this PC. Sharper runs as your normal user. Local chat needs no certificate or firewall rule. **Stop server** closes the local session.

With the server stopped, **Character transfer** previews supported saves or retail exports and imports the chosen characters into the local pilot account. **Seed starter market** places a finite test supply of Tritanium, Pyerite and Ibis sell orders at Jita IV – Moon 4. Each world receives this supply once.

For build 3724492, the signed server package selects the client connection mode. Local setup writes the server address and crypto mode to `tq/common.ini`, and the local chat and crash preferences to `tq/cache/prefs.ini`, the file used with `/LUA:OFF`. Package 0.1.2 expects Placebo. A subsequent local package can declare its supported mode in `Launcher.ClientCryptoPack`. **World setup → Apply client settings only** reapplies these settings to an installed world without starting EVE or the database. Setup can restore recognized earlier launcher edits from verified entries in the original client ZIP. Custom binary edits require a fresh client or a manual review.

Same-PC Play requires a server package with local plaintext support. The launcher checks Windows network isolation before starting EVE. The game reaches the relay at 127.0.0.1. The launcher forwards the six game-service ports to Sharper at 127.0.0.2. Both addresses stay on this PC. Local chat and the gateway work without installing a certificate. The server discards automatic crash posts that reach its local sink. Explicit in-game reports and attachments can be stored under `bug-reports` in the world folder. A team release can configure an HTTPS bug-report relay.

## Run from source

With the .NET 8 SDK, run the following command from the repository root to open the desktop UI.

```powershell
dotnet run --project App/EveSharper.Launcher.csproj
```

## Build and publish the player download

On Windows x64 with the .NET 8 SDK and Python 3.12, run the same command GitHub Actions uses. It obtains the pinned runtime distributions, checks their hashes, runs the installation checks and starts the standalone executable in a folder by itself to verify its embedded player support. The output directory must be new.

```powershell
python tools/build-launcher.py --output artifacts/download
```

Pull requests and pushes to `main` build and test the launcher on a GitHub-hosted Windows runner. To publish a new launcher, push a new tag such as `launcher-v1.0.0` on the intended commit. GitHub publishes the EXE and its SHA-256 checksum under that tag and makes it the latest release. Publish launcher versions in ascending order. The player download link above starts working with the first launcher release.

## Server downloads

On startup the standalone launcher checks for a stable `server-vX.Y.Z` release. First installation becomes available when the team publishes its first signed player-compatible server package. Server releases use GitHub’s `make_latest: false` so the player download link continues to select the launcher. The launcher build workflow has access only to this public repository.

For an offline server package, place the signed release in a `server` folder beside the EXE or select **Open server ZIP**. Keep `evesharper-release.json` and its `.sig` beside the ZIP. Both local and online installs verify the same signature, size and SHA-256 before extraction.

The online channel reads GitHub Releases anonymously and pins the community repository name and numeric ID. **Update** installs a new version alongside the old runtime. Compatible updates reuse the client and static cache. A failed world preparation reselects the previous runtime. Server runtimes live under `%LOCALAPPDATA%\EveSharper\Server` by default. World data lives in the folder selected during setup.

The official channel and public verification key are included in `App/server-channel.json` and `App/release-key.pem`. New server versions appear under the community repository's Releases tab. [Public releases](https://github.com/EveSharper/EveSharper-Launcher/releases)

Run the download verification checks with `dotnet run --project checks/ServerFeed.Checks.csproj`.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492)
