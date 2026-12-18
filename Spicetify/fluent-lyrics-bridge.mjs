(async function fluentLyricsBridge() {
  const BRIDGE_URL = "ws://127.0.0.1:47839/lyrics";
  const LYRICSTIFY_URL = "https://api.lyricstify.vercel.app/v1/lyrics";
  const LRCLIB_URL = "https://lrclib.net/api/get";
  const LOG_PREFIX = "[fluent-lyrics-bridge]";
  const STORAGE_PREFIX = "fluent-lyrics-bridge:";
  const SOURCE_KEYS = ["localDb", "moreSources", "spotify", "lyricstify", "lrclib", "localOverride"];

  const state = {
    socket: null,
    reconnectTimer: null,
    currentTrackId: null,
    currentLyrics: [],
    currentProvider: null,
    currentSyncType: null,
    currentLanguage: null,
    currentIsLocalOverride: false,
    localSignature: null,
    localMisses: 0,
    localRefreshBusy: false,
    lastLineIndex: -1,
    lastProgressSentAt: 0,
    lyricsRequestGeneration: 0,
    connected: false,
    remoteSettings: null,
    remoteApp: null,
    remoteStatus: null,
  };

  // Spotify-owned preferences (the exe never sees these).
  function loadPrefs() {
    let stored = {};
    try {
      stored = JSON.parse(localStorage.getItem(`${STORAGE_PREFIX}prefs`) ?? "{}") ?? {};
    } catch {
      stored = {};
    }
    const sources = {};
    for (const key of SOURCE_KEYS) sources[key] = stored.sources?.[key] !== false;
    return { sources };
  }

  const prefs = loadPrefs();

  function savePrefs() {
    localStorage.setItem(`${STORAGE_PREFIX}prefs`, JSON.stringify(prefs));
  }

  function sourceEnabled(key) {
    return prefs.sources[key] !== false;
  }

  const listeners = new Set();
  function notify() {
    for (const listener of listeners) {
      try {
        listener();
      } catch (error) {
        debug("Panel render failed", error);
      }
    }
  }

  class StaleTrackRequestError extends Error {
    constructor() {
      super("Lyrics request belongs to a previous track");
      this.name = "StaleTrackRequestError";
    }
  }

  function debug(message, detail) {
    if (detail === undefined) console.debug(`${LOG_PREFIX} ${message}`);
    else console.debug(`${LOG_PREFIX} ${message}`, detail);
  }

  function waitForSpicetify() {
    return new Promise((resolve) => {
      const interval = setInterval(() => {
        if (window.Spicetify?.Player && window.Spicetify?.Platform) {
          clearInterval(interval);
          resolve();
        }
      }, 300);
    });
  }

  function connect() {
    if (state.socket && state.socket.readyState <= WebSocket.OPEN) return;

    try {
      const socket = new WebSocket(BRIDGE_URL);
      state.socket = socket;
      socket.onopen = () => {
        state.connected = true;
        send({ type: "hello", client: "spicetify" });
        sendTrack();
        sendLyrics();
        sendProgress(true);
        notify();
      };
      socket.onmessage = (event) => handleBridgeMessage(event.data);
      socket.onclose = () => {
        if (state.socket === socket && state.connected) {
          state.connected = false;
          state.remoteStatus = null;
          notify();
        }
        scheduleReconnect();
      };
      socket.onerror = scheduleReconnect;
    } catch {
      scheduleReconnect();
    }
  }

  function scheduleReconnect() {
    if (state.reconnectTimer) return;
    state.reconnectTimer = setTimeout(() => {
      state.reconnectTimer = null;
      connect();
    }, 1500);
  }

  function handleBridgeMessage(raw) {
    let message;
    try {
      message = JSON.parse(raw);
    } catch {
      return;
    }

    if (message?.type === "settings") {
      state.remoteSettings = message.values ?? {};
      state.remoteApp = message.app ?? {};
      notify();
    } else if (message?.type === "lyricsStatus") {
      state.remoteStatus = message;
      notify();
    }
  }

  function setRemoteSetting(key, value) {
    if (state.remoteSettings) state.remoteSettings[key] = value;
    send({ type: "setSetting", key, value });
    notify();
  }

  function send(payload) {
    if (!state.socket || state.socket.readyState !== WebSocket.OPEN) return;
    state.socket.send(JSON.stringify(payload));
  }

  function getTrack() {
    const item = Spicetify.Player.data?.item;
    if (!item) return null;

    const uri = item.uri ?? "";
    const trackId = item.metadata?.id ?? uri.split(":").pop() ?? "";
    const artists = item.artists?.map((artist) => artist.name).join(", ") || item.metadata?.artist_name || "";
    const durationMs = Number(item.duration?.milliseconds ?? item.metadata?.duration ?? 0);

    return {
      uri,
      trackId,
      title: item.name ?? item.metadata?.title ?? "",
      artist: artists,
      album: item.album?.name ?? item.metadata?.album_title ?? "",
      durationMs,
    };
  }

  function getProgressMs() {
    const progress = Spicetify.Player.getProgress?.();
    return Number.isFinite(progress) ? Math.round(progress) : 0;
  }

  function getCurrentLineIndex(positionMs = getProgressMs()) {
    let match = -1;
    for (let index = 0; index < state.currentLyrics.length; index++) {
      const line = state.currentLyrics[index];
      const endMs = line.endMs > line.startMs
        ? line.endMs
        : (state.currentLyrics[index + 1]?.startMs ?? Number.MAX_SAFE_INTEGER);

      if (positionMs >= line.startMs && positionMs < endMs) return index;
      if (positionMs >= line.startMs) match = index;
    }
    return match;
  }

  function sendTrack() {
    const track = getTrack();
    if (!track) return;
    send({ type: "track", ...track });
  }

  function sendLyrics() {
    const track = getTrack();
    if (!track) return;

    send({
      type: "lyrics",
      trackId: track.trackId,
      provider: state.currentProvider,
      syncType: state.currentSyncType,
      language: state.currentLanguage,
      localOverride: state.currentIsLocalOverride,
      lines: state.currentLyrics,
    });
  }

  function sendProgress(force = false) {
    const now = Date.now();
    if (!force && now - state.lastProgressSentAt < 250) return;
    state.lastProgressSentAt = now;

    const positionMs = getProgressMs();
    const currentLineIndex = getCurrentLineIndex(positionMs);
    state.lastLineIndex = currentLineIndex;

    send({
      type: "progress",
      positionMs,
      currentLineIndex,
      isPlaying: Spicetify.Player.isPlaying?.() ?? false,
    });
  }

  async function loadLyricsForCurrentTrack() {
    const track = getTrack();
    if (!track?.trackId || track.trackId === state.currentTrackId) return;

    state.currentTrackId = track.trackId;
    state.currentLyrics = [];
    state.currentProvider = null;
    state.currentSyncType = null;
    state.currentLanguage = null;
    state.currentIsLocalOverride = false;
    state.localSignature = null;
    state.localMisses = 0;
    state.lastLineIndex = -1;
    const requestGeneration = ++state.lyricsRequestGeneration;

    sendTrack();
    sendLyrics();

    try {
      const local = await fetchLocalSpicyLyrics(track);
      assertTrackRequestCurrent(track, requestGeneration);
      if (local) {
        applyLyrics(local, true);
        return;
      }

      const lyrics = await fetchLyrics(track, requestGeneration);
      assertTrackRequestCurrent(track, requestGeneration);
      if (!state.currentIsLocalOverride) applyLyrics(lyrics, false);
    } catch (error) {
      if (error instanceof StaleTrackRequestError) return;
      send({
        type: "error",
        trackId: track.trackId,
        message: error instanceof Error ? error.message : String(error),
      });
    }
  }

  function applyLyrics(lyrics, isLocalOverride) {
    state.currentLyrics = lyrics.lines;
    state.currentProvider = lyrics.provider;
    state.currentSyncType = lyrics.syncType;
    state.currentLanguage = lyrics.language;
    state.currentIsLocalOverride = isLocalOverride;
    state.localSignature = isLocalOverride ? JSON.stringify(lyrics.lines) : null;
    state.localMisses = 0;
    sendLyrics();
    sendProgress(true);
  }

  async function fetchLocalSpicyLyrics(track) {
    if (!sourceEnabled("localDb")) return null;
    const manager = window.SpicyLyrics?.db?.objectStores?.lyricsStore?.manager;
    if (!track.uri || typeof manager?.get !== "function") return null;
    try {
      // This is the user's IndexedDB TTML override, not Spicy's remote cache.
      const payload = await manager.get(track.uri);
      if (payload?.source !== "ldb") return null;
      return mapLocalSpicyLyrics(payload);
    } catch (error) {
      debug("Local Lyrics DB read failed", error);
      return null;
    }
  }

  function mapLocalSpicyLyrics(payload) {
    const content = Array.isArray(payload?.Content) ? payload.Content : [];
    let lines;
    let syncType;
    if (payload?.Type === "Line") {
      syncType = "LINE_SYNCED";
      lines = content.filter((entry) => !entry.Type || entry.Type === "Vocal")
        .map((entry) => ({
          startMs: localTimeToMs(entry.StartTime),
          endMs: localTimeToMs(entry.EndTime),
          text: localDisplayText(entry).trim(),
        }));
    } else if (payload?.Type === "Syllable") {
      syncType = "SYLLABLE_SYNCED";
      lines = content.filter((entry) => !entry.Type || entry.Type === "Vocal")
        .map((entry) => {
          const lead = entry.Lead;
          const syllables = Array.isArray(lead?.Syllables) ? lead.Syllables : [];
          const words = syllables.map((word) => ({
            startMs: localTimeToMs(word.StartTime),
            endMs: localTimeToMs(word.EndTime),
            text: localDisplayText(word),
          })).filter((word) => Number.isFinite(word.startMs) && word.text);
          let text = "";
          for (let index = 0; index < syllables.length; index++) {
            const value = localDisplayText(syllables[index]);
            if (!value) continue;
            text += (index > 0 && syllables[index - 1]?.IsPartOfWord !== true ? " " : "") + value;
          }
          return {
            startMs: localTimeToMs(lead?.StartTime ?? syllables[0]?.StartTime),
            endMs: localTimeToMs(lead?.EndTime ?? syllables[syllables.length - 1]?.EndTime),
            text: text.trim(),
            words,
          };
        });
    } else {
      return null; // Static TTML has no line timestamps.
    }

    lines = lines.filter((line) => Number.isFinite(line.startMs) && line.text &&
      line.text.split(/\r?\n/).filter((part) => part.trim()).length <= 2);
    lines.sort((a, b) => a.startMs - b.startMs);
    for (let index = 0; index < lines.length - 1; index++) {
      if (!(lines[index].endMs > lines[index].startMs))
        lines[index].endMs = lines[index + 1].startMs;
    }
    return lines.length ? { provider: "spicy-local-ttml", syncType, language: null, lines } : null;
  }

  function localTimeToMs(value) {
    const seconds = Number(value);
    return Number.isFinite(seconds) && seconds >= 0 ? Math.round(seconds * 1000) : Number.NaN;
  }

  function localDisplayText(entry) {
    const original = typeof entry?.Text === "string" ? entry.Text : "";
    if (original.replace(/[\u200B-\u200D\u2060\uFEFF]/g, "").trim()) return original;
    return typeof entry?.TransliteratedText === "string" ? entry.TransliteratedText : "";
  }

  async function refreshLocalLyrics() {
    if (state.localRefreshBusy) return;
    const track = getTrack();
    if (!track?.trackId || track.trackId !== state.currentTrackId) return;
    const generation = state.lyricsRequestGeneration;
    state.localRefreshBusy = true;
    try {
      const local = await fetchLocalSpicyLyrics(track);
      assertTrackRequestCurrent(track, generation);
      if (local) {
        state.localMisses = 0;
        const signature = JSON.stringify(local.lines);
        if (!state.currentIsLocalOverride || signature !== state.localSignature)
          applyLyrics(local, true);
      } else if (state.currentIsLocalOverride && (!sourceEnabled("localDb") || ++state.localMisses >= 2)) {
        state.currentIsLocalOverride = false;
        state.currentLyrics = [];
        state.currentProvider = null;
        state.currentSyncType = null;
        state.localSignature = null;
        send({ type: "localLyricsCleared", trackId: track.trackId });
        const fallback = await fetchLyrics(track, generation);
        assertTrackRequestCurrent(track, generation);
        if (!state.currentIsLocalOverride) applyLyrics(fallback, false);
      }
    } catch (error) {
      if (!(error instanceof StaleTrackRequestError)) debug("Local Lyrics DB refresh failed", error);
    } finally {
      state.localRefreshBusy = false;
    }
  }

  function assertTrackRequestCurrent(track, requestGeneration) {
    const current = getTrack();
    if (
      requestGeneration !== state.lyricsRequestGeneration ||
      current?.trackId !== track.trackId ||
      current?.uri !== track.uri
    ) {
      throw new StaleTrackRequestError();
    }
  }

  async function fetchLyrics(track, requestGeneration) {
    const providers = [
      // FluentFlyout's native service owns the authenticated Spicy API call.
      // This extension supplies only non-Spicy synced fallback providers.
      ["moreSources", () => fetchMoreSources(track)],
      ["spotify", () => fetchSpotifyColorLyrics(track.trackId)],
      ["lyricstify", () => fetchLyricstify(track.trackId)],
      ["lrclib", () => fetchLrclib(track)],
      ["localOverride", () => fetchLocalOverride(track.trackId)],
    ].filter(([key]) => sourceEnabled(key)).map(([, provider]) => provider);

    for (const provider of providers) {
      assertTrackRequestCurrent(track, requestGeneration);
      try {
        const result = await provider();
        assertTrackRequestCurrent(track, requestGeneration);
        // A plain-text response has no real line positions. Never treat its
        // array index (or a single full-song text blob) as a playback time.
        if (result?.lines?.length && result.syncType !== "UNSYNCED") return result;
      } catch (error) {
        if (error instanceof StaleTrackRequestError) throw error;
        // Try the next provider.
      }
    }

    throw new Error("No lyrics found");
  }

  // AMLL TTML DB, NetEase, QQ Music and LRCLIB, looked up by the Spicy Lyrics
  // fork (window.SpicyLyrics.lyrics.moreSources) through the cache its lyrics
  // page shares, word-timed results first.
  async function fetchMoreSources(track) {
    const moreSources = window.SpicyLyrics?.lyrics?.moreSources;
    if (typeof moreSources !== "function") throw new Error("Spicy Lyrics more sources unavailable");
    const item = Spicetify.Player.data?.item;
    const artists = item?.uri === track.uri && Array.isArray(item.artists)
      ? item.artists.map((artist) => artist?.name).filter(Boolean)
      : track.artist.split(/\s*,\s*/).filter(Boolean);
    const hit = await moreSources({
      uri: track.uri,
      title: track.title,
      artists,
      durationSec: (track.durationMs || 0) / 1000,
    });
    const mapped = hit?.lyrics ? mapLocalSpicyLyrics(hit.lyrics) : null;
    if (!mapped) throw new Error("No lyrics from more sources");
    return { ...mapped, provider: `more-sources:${hit.source}` };
  }

  async function fetchSpotifyColorLyrics(trackId) {
    const endpoint = `https://spclient.wg.spotify.com/color-lyrics/v2/track/${encodeURIComponent(trackId)}?format=json&market=from_token`;
    const response = await Spicetify.CosmosAsync.get(endpoint);
    const lyrics = response?.lyrics ?? response;
    const lines = normalizeSpotifyLines(lyrics?.lines ?? []);

    return {
      provider: "spotify-color-lyrics",
      syncType: lyrics?.syncType ?? "LINE_SYNCED",
      language: lyrics?.language ?? null,
      lines,
    };
  }

  async function fetchLyricstify(trackId) {
    const response = await fetch(`${LYRICSTIFY_URL}/${encodeURIComponent(trackId)}`);
    if (!response.ok) throw new Error(`Lyricstify ${response.status}`);

    const data = await response.json();
    const lyrics = data?.lyrics;
    const lines = normalizeSpotifyLines(lyrics?.lines ?? []);

    return {
      provider: "lyricstify",
      syncType: lyrics?.syncType ?? "LINE_SYNCED",
      language: lyrics?.language ?? null,
      lines,
    };
  }

  async function fetchLrclib(track) {
    const params = new URLSearchParams({
      track_name: track.title,
      artist_name: track.artist,
      album_name: track.album ?? "",
      duration: Math.round((track.durationMs || 0) / 1000).toString(),
    });
    const response = await fetch(`${LRCLIB_URL}?${params.toString()}`);
    if (!response.ok) throw new Error(`LRCLIB ${response.status}`);

    const data = await response.json();
    const synced = parseLrc(data?.syncedLyrics ?? "");
    return {
      provider: "lrclib",
      syncType: "LINE_SYNCED",
      language: null,
      lines: synced,
    };
  }

  async function fetchLocalOverride(trackId) {
    const raw = localStorage.getItem(`fluent-lyrics-bridge:local:${trackId}`);
    if (!raw) throw new Error("No local lyrics override");

    let parsed;
    try {
      parsed = JSON.parse(raw);
    } catch {
      parsed = null;
    }

    if (parsed?.lines?.length) {
      return {
        provider: "local",
        syncType: parsed.syncType ?? "LINE_SYNCED",
        language: parsed.language ?? null,
        lines: parsed.lines,
      };
    }

    const ttml = parseTtml(raw);
    if (ttml.length) {
      return {
        provider: "local-ttml",
        syncType: "LINE_SYNCED",
        language: null,
        lines: ttml,
      };
    }

    const lrc = parseLrc(raw);
    if (lrc.length) {
      return {
        provider: "local-lrc",
        syncType: "LINE_SYNCED",
        language: null,
        lines: lrc,
      };
    }

    throw new Error("Local lyrics override is not JSON, TTML, or LRC");
  }

  function normalizeSpotifyLines(lines) {
    return lines
      .map((line, index) => {
        const startMs = Number(line.startTimeMs ?? line.startMs ?? 0);
        const endMs = Number(line.endTimeMs ?? line.endMs ?? 0);
        return {
          startMs,
          endMs,
          text: String(line.words ?? line.text ?? "").trim(),
          words: Array.isArray(line.syllables)
            ? line.syllables.map((word) => ({
                startMs: Number(word.startTimeMs ?? word.startMs ?? startMs),
                endMs: Number(word.endTimeMs ?? word.endMs ?? 0),
                text: String(word.words ?? word.text ?? ""),
              }))
            : undefined,
          index,
        };
      })
      .filter((line) => line.text);
  }

  function parseLrc(lrc) {
    return lrc
      .split(/\r?\n/)
      .map((line) => {
        const match = line.match(/^\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\](.*)$/);
        if (!match) return null;

        const minutes = Number(match[1]);
        const seconds = Number(match[2]);
        const fraction = (match[3] ?? "0").padEnd(3, "0").slice(0, 3);
        const startMs = minutes * 60000 + seconds * 1000 + Number(fraction);
        const text = match[4].trim();

        return text ? { startMs, endMs: 0, text } : null;
      })
      .filter(Boolean);
  }

  function parseTtml(ttml) {
    const parser = new DOMParser();
    const document = parser.parseFromString(ttml, "application/xml");
    return [...document.querySelectorAll("p")]
      .map((node) => {
        const startMs = parseTtmlTime(node.getAttribute("begin"));
        const endMs = parseTtmlTime(node.getAttribute("end"));
        const text = node.textContent?.replace(/\s+/g, " ").trim() ?? "";
        return Number.isFinite(startMs) && text ? { startMs, endMs: Number.isFinite(endMs) ? endMs : 0, text } : null;
      })
      .filter(Boolean);
  }

  function parseTtmlTime(value) {
    if (!value) return Number.NaN;
    const clock = value.match(/^(\d+):(\d{2}):(\d{2})(?:\.(\d{1,3}))?$/);
    if (clock) {
      return Number(clock[1]) * 3600000 +
        Number(clock[2]) * 60000 +
        Number(clock[3]) * 1000 +
        Number((clock[4] ?? "0").padEnd(3, "0").slice(0, 3));
    }

    const unit = value.match(/^(\d+(?:\.\d+)?)(ms|s)$/);
    if (unit) return Number(unit[1]) * (unit[2] === "s" ? 1000 : 1);

    return Number.NaN;
  }

  connect();
  await waitForSpicetify();

  installSettingsPanel();

  Spicetify.Player.addEventListener("songchange", () => {
    state.lyricsRequestGeneration++;
    state.currentTrackId = null;
    loadLyricsForCurrentTrack();
  });
  Spicetify.Player.addEventListener("onprogress", () => sendProgress());
  Spicetify.Player.addEventListener("onplaypause", () => sendProgress(true));

  // Player metadata can arrive after extensions on newer Spotify clients.
  // Polling is cheap because the track-id guard makes this a no-op once loaded.
  setInterval(loadLyricsForCurrentTrack, 1000);
  setInterval(refreshLocalLyrics, 3000);
  loadLyricsForCurrentTrack();

  // ---------------------------------------------------------------------------
  // Top bar button + settings panel
  // ---------------------------------------------------------------------------

  function reloadLyricsForCurrentTrack() {
    state.lyricsRequestGeneration++;
    state.currentTrackId = null;
    loadLyricsForCurrentTrack();
  }

  function installSettingsPanel() {
    if (!Spicetify.Topbar?.Button) {
      setTimeout(installSettingsPanel, 300);
      return;
    }

    const ICON = `<svg viewBox="0 0 16 16" width="16" height="16" fill="currentColor" aria-hidden="true"><path d="M1.5 3.25A1.75 1.75 0 0 1 3.25 1.5h9.5a1.75 1.75 0 0 1 1.75 1.75v6.5a1.75 1.75 0 0 1-1.75 1.75H8.6l-3.05 2.6A.75.75 0 0 1 4.3 13.5v-1.99H3.25A1.75 1.75 0 0 1 1.5 9.75zm1.75-.25a.25.25 0 0 0-.25.25v6.5c0 .14.11.25.25.25h1.8a.75.75 0 0 1 .75.75v1.12l2.07-1.76a.75.75 0 0 1 .49-.18h4.39a.25.25 0 0 0 .25-.25v-6.5a.25.25 0 0 0-.25-.25zM4.5 5.25A.75.75 0 0 1 5.25 4.5h5.5a.75.75 0 0 1 0 1.5h-5.5a.75.75 0 0 1-.75-.75m0 2.5a.75.75 0 0 1 .75-.75h3a.75.75 0 0 1 0 1.5h-3a.75.75 0 0 1-.75-.75"/></svg>`;

    injectStyles();

    const panel = el("div", "ffl-panel");
    panel.setAttribute("role", "dialog");
    panel.setAttribute("aria-label", "FluentFlyout");
    panel.hidden = true;
    document.body.appendChild(panel);

    const button = new Spicetify.Topbar.Button("FluentFlyout", ICON, () => toggle(), false, true);

    // Sit just left of the Spicy Lyrics connection pill (or first in the right
    // group without it). Spotify and Spicy re-render the top bar, so re-place
    // the button whenever it changes.
    function placeButton() {
      const wrapper = button.element?.closest(".spicetify-topbar-button") ?? button.element;
      const container = document.querySelector(".main-topBar-topbarContentRight");
      if (!wrapper || !container) return;
      const target = container.querySelector(":scope > .SLT_ConnectionIndicator") ?? container.firstElementChild;
      if (!target || target === wrapper) return;
      if (wrapper.parentElement === container && wrapper.nextElementSibling === target) return;
      container.insertBefore(wrapper, target);
    }
    let placeQueued = false;
    const topBarObserver = new MutationObserver(() => {
      if (placeQueued) return;
      placeQueued = true;
      // setTimeout, not requestAnimationFrame: rAF never fires while the Spotify
      // window is hidden or covered, which left the button misplaced.
      setTimeout(() => {
        placeQueued = false;
        placeButton();
      }, 50);
    });
    // Watch only the right-hand top bar group, not the whole document: a
    // subtree observer on document.body fired on every UI change (lyrics
    // animation, page navigation) and slowed Spotify down. When Spotify
    // re-mounts the top bar, the slow check below moves the observer over.
    let observedContainer = null;
    function watchTopBar() {
      const container = document.querySelector(".main-topBar-topbarContentRight");
      if (container && container !== observedContainer) {
        topBarObserver.disconnect();
        topBarObserver.observe(container, { childList: true });
        observedContainer = container;
      }
      placeButton();
    }
    setInterval(watchTopBar, 1000);
    watchTopBar();

    function toggle(force) {
      const open = force ?? panel.hidden;
      panel.hidden = !open;
      button.active = open;
      if (open) {
        if (state.connected) send({ type: "getSettings" });
        render();
        position();
      }
    }

    function position() {
      const rect = button.element?.getBoundingClientRect();
      if (!rect) return;
      const width = panel.offsetWidth || 340;
      const left = Math.min(Math.max(8, rect.right - width), window.innerWidth - width - 8);
      panel.style.left = `${left}px`;
      panel.style.top = `${rect.bottom + 8}px`;
    }

    document.addEventListener("mousedown", (event) => {
      if (panel.hidden) return;
      if (panel.contains(event.target) || button.element?.contains(event.target)) return;
      toggle(false);
    }, true);
    document.addEventListener("keydown", (event) => {
      if (event.key === "Escape" && !panel.hidden) toggle(false);
    });
    window.addEventListener("resize", () => {
      if (!panel.hidden) position();
    });

    function render() {
      if (panel.hidden) return;
      const remote = state.remoteSettings;
      const live = Boolean(state.connected && remote);
      const app = state.remoteApp ?? {};
      const status = state.remoteStatus;

      panel.replaceChildren();

      const header = el("div", "ffl-header");
      header.append(
        el("div", "ffl-title", "FluentFlyout"),
        el("span", `ffl-badge ${state.connected ? "is-on" : "is-off"}`, state.connected ? "Running" : "Not running"));
      panel.append(header);

      if (!state.connected) {
        // Spotify cannot start programs. FluentFlyoutSpotifyWatcher.exe starts
        // FluentFlyout the next time Spotify opens; until then open it by hand.
        const box = el("div", "ffl-notice");
        box.append(el("p", null,
          "FluentFlyout is not running. With \"Run with Spotify\" on, it starts the next time Spotify opens. " +
          "To start it now, open FluentFlyout.exe."));
        panel.append(box);
      }

      if (status?.provider || status?.syncType) {
        const now = el("div", "ffl-now");
        now.append(
          el("span", "ffl-now-label", "Current lyrics"),
          el("span", "ffl-now-value",
            [formatProvider(status.provider), formatSync(status.syncType)].filter(Boolean).join(" · ")));
        panel.append(now);
      }

      section("Lyrics", [
        remoteToggle("LyricsBridgeEnabled", "Show lyrics", "Master switch for lyrics in FluentFlyout"),
        remoteToggle("LyricsShowInTaskbar", "Taskbar widget", "Show the current line on the taskbar", "LyricsBridgeEnabled"),
        remoteToggle("LyricsKaraokeEnabled", "Karaoke fill", "Fill the taskbar line as it is sung", "LyricsBridgeEnabled"),
        remoteToggle("LyricsShowInMediaFlyout", "Media flyout", "Show lyrics when the media flyout opens", "LyricsBridgeEnabled"),
        remoteToggle("LyricsCurrentLineOnly", "Current line only", "Hide the previous and next lines in the flyout", "LyricsBridgeEnabled"),
      ]);

      section("Sources", [
        localSourceToggle("localDb", "Spicy Local Lyrics DB", "Your uploaded TTML, always first"),
        remoteToggle("LyricsSpicyApiEnabled", "Spicy Lyrics API",
          live && app.spicyKeyConfigured === false ? "No API key found on this PC" : "Word-synced lyrics from Spicy Lyrics"),
        localSourceToggle("moreSources", "More sources", "AMLL, NetEase, QQ Music, LRCLIB through Spicy Lyrics"),
        localSourceToggle("spotify", "Spotify", "Spotify's own synced lyrics"),
        localSourceToggle("lyricstify", "Lyricstify", "Spotify lyrics mirror"),
        localSourceToggle("lrclib", "LRCLIB", "Community synced lyrics"),
        localSourceToggle("localOverride", "Local override", "Lyrics saved in Spotify's localStorage"),
      ]);

      section("App", [
        remoteToggle("LaunchWithSpotify", "Run with Spotify", "Start FluentFlyout with Spotify and close it when Spotify closes"),
        remoteToggle("NIconHide", "Hide tray icon", "Use this panel instead of the tray icon"),
      ]);

      const footer = el("div", "ffl-footer");
      const advanced = el("button", "ffl-btn", "Advanced settings");
      advanced.disabled = !state.connected;
      advanced.onclick = () => {
        send({ type: "openSettings" });
        toggle(false);
      };
      const quit = el("button", "ffl-btn ffl-btn-quiet", "Quit FluentFlyout");
      quit.disabled = !state.connected;
      // The watcher only relaunches it the next time Spotify starts.
      quit.onclick = () => send({ type: "quit" });
      footer.append(advanced, quit);
      panel.append(footer);

      if (app.version) panel.append(el("div", "ffl-version", `FluentFlyout ${app.version}`));

      function section(name, rows) {
        const wrapper = el("div", "ffl-section");
        wrapper.append(el("div", "ffl-section-title", name), ...rows);
        panel.append(wrapper);
      }

      function remoteToggle(key, label, hint, dependsOn) {
        const value = remote?.[key];
        const disabled = !live || typeof value !== "boolean" || Boolean(dependsOn && remote?.[dependsOn] === false);
        return toggleRow(label, hint, value === true, disabled, (checked) => setRemoteSetting(key, checked));
      }

      function localSourceToggle(key, label, hint) {
        return toggleRow(label, hint, sourceEnabled(key), false, (checked) => {
          prefs.sources[key] = checked;
          savePrefs();
          reloadLyricsForCurrentTrack();
          render();
        });
      }
    }

    function toggleRow(label, hint, checked, disabled, onChange) {
      const row = el("label", `ffl-row${disabled ? " is-disabled" : ""}`);
      const text = el("span", "ffl-row-text");
      text.append(el("span", "ffl-row-label", label));
      if (hint) text.append(el("span", "ffl-row-hint", hint));
      const input = document.createElement("input");
      input.type = "checkbox";
      input.className = "ffl-switch";
      input.checked = checked;
      input.disabled = disabled;
      input.onchange = () => onChange(input.checked);
      row.append(text, input);
      return row;
    }

    listeners.add(render);
  }

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }

  function formatProvider(provider) {
    if (!provider) return "";
    if (provider.startsWith("Spicy Lyrics")) return "Spicy Lyrics API";
    if (provider.startsWith("more-sources:")) {
      const sources = { "ttml-db": "AMLL TTML DB", ncm: "NetEase", qqm: "QQ Music", lrclib: "LRCLIB" };
      return sources[provider.slice("more-sources:".length)] ?? "More sources";
    }
    const names = {
      "spicy_lyrics": "Spicy Lyrics API",
      "spicy-local-ttml": "Spicy Local DB",
      "spotify-color-lyrics": "Spotify",
      "lyricstify": "Lyricstify",
      "lrclib": "LRCLIB",
      "local": "Local override",
      "local-ttml": "Local override",
      "local-lrc": "Local override",
    };
    return names[provider] ?? provider;
  }

  function formatSync(syncType) {
    if (!syncType) return "";
    const upper = String(syncType).toUpperCase();
    if (upper.startsWith("SYLLABLE")) return "Word synced";
    if (upper.startsWith("LINE")) return "Line synced";
    return String(syncType);
  }

  function injectStyles() {
    if (document.getElementById("ffl-styles")) return;
    const style = document.createElement("style");
    style.id = "ffl-styles";
    style.textContent = `
      .ffl-panel {
        position: fixed; z-index: 9999; width: 340px; max-height: calc(100vh - 96px);
        overflow-y: auto; padding: 16px; box-sizing: border-box; border-radius: 12px;
        background: var(--spice-card, #282828); color: var(--spice-text, #fff);
        box-shadow: 0 16px 24px rgba(0,0,0,.3), 0 6px 8px rgba(0,0,0,.2);
        font-size: 14px; line-height: 1.4;
      }
      .ffl-panel[hidden] { display: none; }
      .ffl-header { display: flex; align-items: center; justify-content: space-between; margin-bottom: 12px; }
      .ffl-title { font-size: 16px; font-weight: 700; }
      .ffl-badge { font-size: 12px; font-weight: 600; padding: 2px 8px; border-radius: 999px; }
      .ffl-badge.is-on { background: rgba(30,215,96,.15); color: #1ed760; }
      .ffl-badge.is-off { background: rgba(255,255,255,.08); color: var(--spice-subtext, #b3b3b3); }
      .ffl-notice { background: rgba(255,255,255,.06); border-radius: 8px; padding: 12px; margin-bottom: 12px; }
      .ffl-notice p { margin: 0 0 10px; color: var(--spice-subtext, #b3b3b3); font-size: 13px; }
      .ffl-now { display: flex; justify-content: space-between; gap: 12px; font-size: 13px;
        padding: 0 0 12px; border-bottom: 1px solid rgba(255,255,255,.08); margin-bottom: 4px; }
      .ffl-now-label { color: var(--spice-subtext, #b3b3b3); }
      .ffl-now-value { font-weight: 600; text-align: right; }
      .ffl-section { padding: 8px 0; }
      .ffl-section + .ffl-section { border-top: 1px solid rgba(255,255,255,.08); }
      .ffl-section-title { font-size: 12px; font-weight: 700; letter-spacing: .04em; text-transform: uppercase;
        color: var(--spice-subtext, #b3b3b3); margin: 4px 0 6px; }
      .ffl-row { display: flex; align-items: center; justify-content: space-between; gap: 12px;
        padding: 6px 0; cursor: pointer; }
      .ffl-row.is-disabled { opacity: .45; cursor: default; }
      .ffl-row-text { display: flex; flex-direction: column; min-width: 0; }
      .ffl-row-label { font-weight: 500; }
      .ffl-row-hint { font-size: 12px; color: var(--spice-subtext, #b3b3b3); }
      .ffl-switch { appearance: none; flex: none; width: 36px; height: 20px; margin: 0; border-radius: 999px;
        background: rgba(255,255,255,.3); position: relative; cursor: inherit; transition: background .15s; }
      .ffl-switch::after { content: ""; position: absolute; top: 2px; left: 2px; width: 16px; height: 16px;
        border-radius: 50%; background: #fff; transition: transform .15s; }
      .ffl-switch:checked { background: #1ed760; }
      .ffl-switch:checked::after { transform: translateX(16px); }
      .ffl-switch:focus-visible { outline: 2px solid #fff; outline-offset: 2px; }
      .ffl-footer { display: flex; gap: 8px; padding-top: 12px; border-top: 1px solid rgba(255,255,255,.08); }
      .ffl-btn { flex: 1; border: 0; border-radius: 999px; padding: 8px 12px; font: inherit; font-size: 13px;
        font-weight: 700; cursor: pointer; background: rgba(255,255,255,.1); color: inherit; }
      .ffl-btn:hover:not(:disabled) { background: rgba(255,255,255,.16); }
      .ffl-btn:disabled { opacity: .45; cursor: default; }
      .ffl-btn-primary { background: #1ed760; color: #000; width: 100%; }
      .ffl-btn-primary:hover:not(:disabled) { background: #3be477; }
      .ffl-btn-quiet { background: transparent; color: var(--spice-subtext, #b3b3b3); }
      .ffl-version { margin-top: 10px; font-size: 11px; color: var(--spice-subtext, #b3b3b3); text-align: center; }
    `;
    document.head.appendChild(style);
  }
})();
