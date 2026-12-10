# EveSharper Launcher

The EveSharper desktop launcher uses C# and Avalonia. On Windows x64 it sets up a local world for EVE client **3724492** and static data export **3720952**. The launcher UI also targets macOS and Linux. Local Play, world setup and EveConsole retail sign-in require the Windows x64 build for now. Saved character files can be opened for preview on the other platforms.

## Server game data

Hosting uses the cache verified by Sharper. Put a matching published cache in the install folder to use it offline. Sharper can download it or, on Windows, rebuild it from the original client and matching export if unavailable. Connecting to a remote world needs no server cache.

To use a different cache mirror, put its full download URL on one line in `static-cache-url.txt` in the folder selected under **Host a world**. Sharper reads it the next time it needs to download the cache. Remove the file to use Archive.org again.

## Set up and play

1. Download and double-click **EveSharper.Launcher.exe** for Windows x64. The executable runs on its own. [Download the latest launcher](https://github.com/EveSharper/EveSharper-Launcher/releases/latest/download/EveSharper.Launcher.exe)
2. Under **Host a world**, select the install folder. **Install** checks for a compatible client, signed server release and static data already there. A fresh client needs 33.2 GB for its download and 52.5 GB to extract. A prepared world keeps its game database.
3. On a new world, **Accounts â†’ Create** sets your local EVE username and password. Sign into EVE to create a fresh character, or import characters from retail or an EveJS file or folder in **Accounts**. Select the destination account, choose **Import**, then choose **Import file or folder** or **Import retail character**. The account list shows the characters saved on each account when the server supports the roster command. Retail uses the official sign-in in your browser. Older worlds keep their original pilot account.
4. **Host a world â†’ Play** starts the database, Sharper and the first EVE window. **Launch another client** opens another window on the same server with its own EVE settings profile. Close windows in EVE. Closing the last one brings the launcher back and leaves the world online. **Stop server** asks for confirmation before ending the session.

The Windows player launcher checks for a newer stable launcher release on startup. It downloads in the background, verifies the GitHub asset checksum and tests the new executable. The next time you open your usual launcher shortcut it starts the verified version. A small indicator beside GitHub appears during a launcher download. An available Sharper server update appears above Play on the hosted world. Install the first version with this feature manually if you previously downloaded an older launcher.

**Connect to a server** installs EVE and its connection helper. Enter the host's address and port (default 26000). **Settings â†’ Connect â†’ Require TLS** is on by default. Turn it off only for a host that explicitly offers plaintext. Press **Play** and sign in to EVE with your world account. A successful connection saves the address and choice. Editing the address or port turns TLS back on. Certificate errors stop the connection.

To host on your home network, enable **Settings â†’ Hosted â†’ Allow other players on my home network**, select the interface and start the world. The launcher passes those settings to Sharper. **Sharper owns the incoming port** and reports when it is ready. Turning the option off leaves the world playable on this PC. Sharing settings take effect on the next world start. Older server packages can still host locally. Sharing requires a package that supports player connections.

For encrypted play, enable **Encrypt player connections** and select the certificate and matching private key in PEM format. Sharper reads those files. Give players the name or IP on the certificate. For unencrypted play, players can use the address shown and turn off **Require TLS**. Anyone on the network path can read unencrypted traffic.

A dedicated host runs EveSharper.Host with its own `ExternalPlayerListener` settings. No graphical launcher is required on the server. Sharper owns player login, available services and access checks. The account gateway, web proxy, report receiver and database remain private. Neither the player launcher nor Sharper creates firewall rules.

The launcher remembers your edits as you type, even if you close it before pressing **Play** or **Install**. New server addresses default to TLS. Returning to a saved address and port restores the protection you chose there. A folder you are typing stays separate from the installed world until setup succeeds. Sharing and certificate selections belong to each world. Remembering a market preset does not seed the market.

Both install modes use the folder selected beside **Install**. Existing game files and matching ZIPs in that folder or its downloads subfolder are reused. **Settings â†’ Hosted** holds home-network sharing, the world database choice and optional portraits. For portraits, put the optional pack in the installation folder as `portraits.zip`. Docker requires a running local Linux container engine.

**Settings â†’ Remove installation** shows the target folder. Choose the components and type **REMOVE** to confirm. Hosted offers the client, server and stopped portable database independently. Connect offers the local client. A shared client serves both modes. Docker volumes stay with Docker. The launcher recycles the selected setup files and preserves the downloaded archives.

The Accounts page groups characters beneath their login. Click the masked password and press Ctrl+C to copy. Windows protects saved passwords for its current user. Accounts without a locally saved password show that directly. **Retireâ€¦** leads to EVEâ€™s character-selection screen, where the account owner starts the biomass timer and confirms retirement after the wait.

First-time hosting needs a server release with both player provisioning and the portable/Docker database commands. An existing portable world created by an earlier launcher can continue using its installed binaries with its original server.

Player packages can declare `"WorldDatabaseProtocol": 1` under `Launcher` in the signed runtime's `appsettings.json`. This lets a build with abbreviated command help expose its database support. The launcher also recognizes the upstream Tools help for the same commands.

**Optional world assets.** Hosted settings starts with **No starter orders**. A server release can pin an external JSON catalog using `Launcher.AssetCatalog` with `Name`, `Bytes` and `Sha256`. The catalog and its files live alongside the archived game assets. The launcher first checks the install folder for a matching file and caches verified downloads by checksum.

Catalog schema 1 uses `ClientBuild` 3724492, `MarketPresets` and optional `Portraits`. A market entry contains `Id`, `Name` and a `File` descriptor. Portraits use a ZIP descriptor. Each file descriptor has the same three fields as the catalog pointer. A release can omit the catalog entirely. A locally supplied `portraits.zip` still works when the release offers no portrait download.

Selecting a market preset previews the choice. **Apply preset** on a stopped world passes it to the server's `apply-market-preset <store> <static-cache> <id> <file>` command. The pack declares `Schema` 1, `ClientBuild`, its immutable `Id`, and `Orders` with station ID, item type ID, quantity, and price in hundredths of an ISK (`StationId`, `TypeId`, `Quantity`, `PriceCents`). Sharper owns the database transaction and records which orders it added.

For build 3724492, the signed server package selects the client connection mode. Local setup writes the server address and crypto mode to `tq/common.ini`, and the local chat and crash preferences to `tq/cache/prefs.ini`, the file used with `/LUA:OFF`. Package 0.1.2 expects Placebo. A subsequent local package can declare its supported mode in `Launcher.ClientCryptoPack`. Opening the launcher rechecks a completed installation and reapplies the hosted connection settings. Explicitly removed components stay removed until you select **Install**. Setup can restore recognized earlier launcher edits from verified entries in the original client ZIP. Custom binary edits require a fresh client or a manual review.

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

On startup the standalone launcher checks for a stable `server-vX.Y.Z` release. First installation becomes available when the team publishes its first signed player-compatible server package. Server releases use GitHubâ€™s `make_latest: false` so the player download link continues to select the launcher. The launcher build workflow has access only to this public repository.

For an offline server package, put the signed server ZIP and its two verification files in the chosen install folder or its server subfolder. Keep `evesharper-release.json` and its `.sig` beside the ZIP. Both local and online installs verify the same signature, size and SHA-256 before extraction.

The online channel reads GitHub Releases anonymously and pins the community repository name and numeric ID. **Update** installs a new version alongside the old runtime. Compatible updates reuse the client and static cache. A failed world preparation reselects the previous runtime. New worlds keep their server runtime in the chosen folder. Existing worlds can reuse their previously installed server. World data lives in the folder selected during setup.

The official channel and public verification key are included in `App/server-channel.json` and `App/release-key.pem`. New server versions appear under the community repository's Releases tab. [Public releases](https://github.com/EveSharper/EveSharper-Launcher/releases)

Run the Windows close-and-reopen checks with `dotnet run --project ui-checks/Preferences.Checks.csproj`. These use disposable profiles.

Run the download verification checks with `dotnet run --project checks/ServerFeed.Checks.csproj`.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492)
