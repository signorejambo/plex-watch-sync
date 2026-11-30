# Plex Watch History Sync

A Windows desktop app that reads watch history from Plex and previews changes before recording them in Trakt and Letterboxd.

## Features

- Connect to Plex with a server address and token.
- Connect to Trakt using OAuth with PKCE.
- Preview supported films and TV episodes before applying updates.
- Skip a destination when its required credentials are not configured.
- Match Plex history to external IDs from Plex metadata.
- Keep access tokens encrypted in the current Windows user profile.

## Download

Download `PlexWatchSync-1.0.1-win-x64.zip` from the [Releases page](https://github.com/signorejambo/plex-watch-sync/releases). Extract it and run `PlexWatchSync.exe`. See the full [setup README](https://github.com/signorejambo/plex-watch-sync/blob/main/README-full.md) for prerequisites and configuration.

## Build from source

Open `src/PlexWatchSyncGui.csproj` in Visual Studio with the .NET desktop development workload, or run:

```powershell
dotnet publish .\src\PlexWatchSyncGui.csproj -c Release -r win-x64 --self-contained false
```

## Configuration and privacy

Settings are stored locally under `%LOCALAPPDATA%\PlexWatchSync\settings.dpapi` and protected with Windows DPAPI for the current user. Do not commit tokens, API keys, or local settings files.

## Help

The app's **Help** button has service-specific instructions for finding Plex and Trakt credentials. The full [README](https://github.com/signorejambo/plex-watch-sync/blob/main/README-full.md) includes setup and system requirements.

## License

MIT. See [LICENSE](LICENSE).



