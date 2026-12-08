# EveSharper Launcher

The official Windows launcher for the EveSharper community targets EVE Online client build **3724492**. It discovers stable server releases, verifies signed downloads, and opens the character transfer preview for retail exports and supported offline saves.

## Run from source

On Windows with the .NET 8 SDK, run the following command from the repository root.

```powershell
dotnet run --project App/EveSharper.Launcher.csproj
```

On startup the launcher checks the public release channel. **Install server** installs the first stable server runtime. When a newer version is available, **Update** downloads and verifies it, installs it alongside the current runtime, then switches the active version. A failed download or extraction leaves the previous version selected. **Save ZIP** saves a verified copy to a file you choose.

The launcher tracks its own installations under `%LOCALAPPDATA%\EveSharper\Server`. A server process already running continues using its original files. **Character transfer** opens a read-only preview. PostgreSQL setup, importing into a live world and starting the game are still in development.

## Server downloads

The launcher reads published GitHub Releases anonymously. Its channel settings pin the community repository by name and numeric ID. Its embedded P-256 public key verifies the manifest, which names the ZIP and records its size and SHA-256 digest. The team's release process signs the manifest and publishes the compiled server.

The official channel and public verification key are included in `App/server-channel.json` and `App/release-key.pem`. New server versions appear under the community repository's Releases tab. [Public releases](https://github.com/EveSharper/EveSharper-Launcher/releases)

Run the download verification checks with `dotnet run --project checks/ServerFeed.Checks.csproj`.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492)
