# Plex Watch History Sync for Windows

Launch `PlexWatchSync.exe` to open version **1.1.0** of the desktop app. Keep the `.dll`, `.deps.json`, and `.runtimeconfig.json` files in the same folder as the executable. The ZIP bundle includes everything needed by the app.

The **Log** page shows key actions in Simple mode and more troubleshooting detail in Verbose mode. Copy the session log when reporting an issue; credentials are not logged.

Use the gear button to open connection settings. **Save & test connections** tests Plex, Trakt, and Letterboxd access; each service shows red on failure and green on success. The **Help** button has service-specific credential instructions. Preview changes, review them, then apply the changes shown. A confirmation appears before updates are sent.

Films can be sent to Trakt and Letterboxd; TV episodes can be sent to Trakt. Trakt requires a client ID and access token. Letterboxd requires an access token. If a destination is missing its credentials, it is skipped and the preview reports the skipped items.

## Requirements

- Windows x64
- Microsoft .NET 10 Desktop Runtime. Install the Windows Desktop Runtime if Windows reports that `PlexWatchSync.exe` needs a newer runtime.
- A Plex server URL and Plex token
- A Trakt client ID and OAuth access token to sync to Trakt (optional if you only want Letterboxd)
- A Letterboxd API client approved for account changes, and an OAuth access token with `content:modify` to sync to Letterboxd (optional if you only want Trakt)

The app saves credentials encrypted with Windows Data Protection for the current Windows account at `%LOCALAPPDATA%\PlexWatchSync\settings.dpapi`. The sync checkpoint is stored at `%LOCALAPPDATA%\PlexWatchSync\state.json` so already-synced history is skipped on the next launch.

## Plex server URL and token

1. Open Plex Web on your home network. The server address is usually `http://<server-name-or-IP>:32400`, for example `http://192.168.1.20:32400`.
2. In Plex Web, open a media item, choose **Get Info**, then **View XML**. Copy the value after `X-Plex-Token=` into the app's **Plex token** field. See Plex's [token instructions](https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/). Treat the token like a password.
3. If your server is shared, enter your Plex account ID in **Plex account ID** to filter history. If left blank, Plex may return history for more than one user.

## Trakt application and token

1. Sign in to Trakt and open [Trakt Developer My Apps](https://developer.trakt.tv/apps).
2. Create a development app for personal use. Register exactly `http://127.0.0.1:43781/callback` as its redirect URI.
3. Copy the app's **Client ID** into Settings and make sure the redirect URI matches exactly.
4. Choose **Connect Trakt (PKCE)**, sign in in the browser, and approve the app. The app completes PKCE and saves the access token for your Windows account. Trakt recommends PKCE for desktop apps; a client secret is not needed. See Trakt's [PKCE guide](https://developer.trakt.tv/docs/pkce).
5. Trakt access tokens expire. If the connection test later fails due to expiration, connect again with **Connect Trakt (PKCE)**.

## Letterboxd API access and token

1. Sign in to Letterboxd and visit [Letterboxd API access](https://letterboxd.com/api-beta/access/) to request an API client. Letterboxd must approve it before it can modify your account.
2. Follow Letterboxd's [API authentication documentation](https://api-docs.letterboxd.com/) to complete Authorization Code OAuth with the `content:modify` scope.
3. Paste the resulting user access token into **Letterboxd access token**. Do not paste the client secret. This app does not refresh Letterboxd access tokens automatically.

## Privacy and files

Credentials are encrypted for the current Windows user. Do not share tokens or screenshots containing tokens. `plex_watch_sync.py` is the earlier command-line version.







## Mirroring changes to unwatched in Plex (1.1.0)

The app can propose removals when an item was previously synced by the app, Plex reported it as watched at sync time, and Plex now explicitly reports the item's view count as zero. Removal candidates appear in the preview and require the usual confirmation before any change is sent.

For Trakt, the app matches the original Plex watch timestamp to the corresponding Trakt history event and removes only that event. Letterboxd only stores a watched flag; its API may refuse to clear the flag if a diary entry, rating, or review exists. On the first 1.1.0 preview, previously synced records that still appear in Plex history and are currently watched can be initialized for future removal tracking. Records already unwatched on that first preview are left alone because the app cannot know when they changed.



