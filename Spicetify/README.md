# FluentFlyout Lyrics Bridge

This folder contains the Spicetify side of the lyrics bridge.

## Install

1. Copy `fluent-lyrics-bridge.mjs` to `%appdata%\spicetify\Extensions\`.
2. Run:

```powershell
spicetify config extensions fluent-lyrics-bridge.mjs
spicetify apply
```

3. Open your built `FluentFlyout.exe` once by hand.

## Settings panel in Spotify

The extension adds a FluentFlyout button to Spotify's top bar, left of the Spicy
Lyrics connection pill. It opens a panel for the lyrics settings, the lyrics
sources, "Run with Spotify", and the tray icon. "Advanced settings" opens the
full FluentFlyout settings window. Source toggles are stored in Spotify's
localStorage; the other switches are FluentFlyout settings sent over the bridge.

## Run with Spotify

Spotify blocks custom URL schemes, so it cannot start programs itself. With
"Run with Spotify" on (the default), FluentFlyout instead:

- Registers a per-user "at log on" scheduled task, `FluentFlyoutSpotifyWatcher`,
  that starts `FluentFlyoutSpotifyWatcher.exe` (same folder), and removes
  FluentFlyout's own startup entry. A Run key entry was not used because this
  Windows build skipped it at sign-in. The watcher has no window, checks for
  Spotify every 2 seconds, uses about 7 MB of private memory, and logs to
  `%APPDATA%\FluentFlyout\spotify-watcher.log`.
- When Spotify starts, the watcher starts FluentFlyout.
- When Spotify closes, FluentFlyout exits within about 6 seconds. The watcher stays.
- "Quit FluentFlyout" in the panel keeps it closed until Spotify is opened again.

Turning "Run with Spotify" off stops the watcher, deletes the scheduled task, and
restores FluentFlyout's own startup entry if its Startup setting is on. If the
build folder moves, open `FluentFlyout.exe` from the new folder once.

The extension connects to `ws://127.0.0.1:47839/lyrics` and sends `track`, `lyrics`, `progress`, `state`, and `error` events. FluentFlyout uses the exact Spotify track ID from the bridge to request `https://api.spicylyrics.org/v1/lyrics/{trackId}` with a Bearer key.

For this machine's local development build, FluentFlyout reads the `spice` Windows environment variable at runtime. A publishable `sl_pk_` client key can instead be supplied through `FLUENTFLYOUT_SPICY_CLIENT_KEY`; never package the `spice` secret with a distributed build. Neither key is written to settings or logs. Restart FluentFlyout after changing an environment variable.

The native client caches successful responses in memory for one hour, spaces requests by at least 1.2 seconds, honors API rate-limit cooldown, and cancels stale track requests. Playback progress does not trigger API calls.

## Lyrics Sources

The lookup order is:

1. User-uploaded TTML in Spicy Lyrics' Local Lyrics DB, matched by the exact Spotify URI.
2. Spicy Lyrics API (native FluentFlyout service), for `Syllable` or `Line` responses.
3. More sources: AMLL TTML DB, NetEase Cloud Music, QQ Music and LRCLIB, looked up
   by the Spicy Lyrics fork (`window.SpicyLyrics.lyrics.moreSources`,
   https://github.com/i3romo/spicy-lyrics/tree/sim-karaoke) through the cache its
   lyrics page shares. Word-timed results are picked first. Skipped when that
   fork isn't installed.
4. Spotify color lyrics through the Spotify desktop client session, if the API is unavailable.
5. Lyricstify by Spotify track ID.
6. Synced LRCLIB lyrics by title, artist, album, and duration.
7. Local override in Spotify localStorage.

Spicy Lyrics syllable timing is converted from seconds to millisecond `words`
entries without flattening it to line-only lyrics. The extension reads Spicy's
user-owned Local Lyrics DB but never its remote cache. It rechecks the local DB
every three seconds so uploaded or removed TTML takes effect on the current
song. Local lyrics take priority even if the API replied first. Other fallback
lyrics are held until the API request finishes and cannot overwrite a
successful API response.

Local override key:

```js
localStorage.setItem(
  "fluent-lyrics-bridge:local:SPOTIFY_TRACK_ID",
  "[00:01.000]Example lyric line"
);
```

The local value can be JSON with `{ lines: [...] }`, LRC, or basic TTML with `<p begin="..." end="...">text</p>` lines.
