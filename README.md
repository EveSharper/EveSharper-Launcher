# EveSharper Launcher

The official Windows launcher for the EveSharper community targets EVE Online client build **3724492**. It discovers stable server releases, verifies signed downloads, and opens the character transfer preview for retail exports and supported offline saves.

## Run from source

On Windows with the .NET 8 SDK, run the following command from the repository root.

```powershell
dotnet run --project App/EveSharper.Launcher.csproj
```

**Check for server build** looks for a stable `server-vMAJOR.MINOR.PATCH` release. When the channel has a published build and a pinned verification key, **Download server ZIP** saves a verified copy to a file you choose. **Character transfer** opens a read-only preview. PostgreSQL setup, importing into a live world and starting the game are still in development.

## Server downloads

The launcher reads published GitHub Releases anonymously. Its channel settings pin the community repository by name and numeric ID. Its embedded P-256 public key verifies the manifest, which names the ZIP and records its size and SHA-256 digest. The private build machine holds the signing key and publishes the compiled server independently.

The official channel and public verification key are included in `App/server-channel.json` and `App/release-key.pem`. New server versions appear under the community repository's Releases tab. [Public releases](https://github.com/EveSharper/EveSharper-Launcher/releases)

Run the download verification checks with `dotnet run --project checks/ServerFeed.Checks.csproj`.

The retail client and static data export are archived separately. [Client and SDE archive](https://archive.org/details/eve-online-3724492)
