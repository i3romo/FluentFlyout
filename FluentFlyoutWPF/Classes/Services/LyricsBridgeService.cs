// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FluentFlyoutWPF.Classes.Services;

public sealed class LyricsBridgeService : IDisposable
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _stateLock = new();
    private readonly SpicyLyricsApiClient _spicyApi = new();

    private Task? _listenTask;
    private System.Threading.Timer? _progressTimer;
    private DateTimeOffset _lastInterpolationAt;
    private LyricsBridgeState _state = new();
    private CancellationTokenSource? _trackRequestCts;
    private int _trackGeneration;
    private bool _apiPending;
    private bool _apiSucceeded;
    private bool _localOverrideActive;
    private JsonElement? _fallbackLyrics;
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _clients = new();

    public event EventHandler<LyricsBridgeState>? StateChanged;

    /// <summary>
    /// Raised (on a worker thread) for control messages from the Spicetify
    /// extension, e.g. hello, setSetting, openSettings, quit. The element is a
    /// detached clone and may be kept.
    /// </summary>
    public event Action<string, JsonElement>? CommandReceived;

    // Only the Spotify desktop client's page may connect. Browsers always send
    // Origin on WebSocket upgrades and a web page cannot forge it, so this
    // keeps any site open in a browser from driving the bridge.
    private const string AllowedOrigin = "https://xpui.app.spotify.com";

    // A full song's word-timed lyrics are well under 200 KB.
    private const int MaxMessageBytes = 1024 * 1024;

    private static readonly HashSet<string> CommandTypes =
        ["hello", "getSettings", "setSetting", "openSettings", "quit"];

    public LyricsBridgeState Current
    {
        get
        {
            lock (_stateLock)
                return _state.Clone();
        }
    }

    private static bool SpicyApiEnabled =>
        FluentFlyout.Classes.Settings.SettingsManager.Current.LyricsSpicyApiEnabled;

    public void Start()
    {
        if (_listenTask != null)
            return;

        try
        {
            _listener.Prefixes.Add("http://127.0.0.1:47839/");
            _listener.Start();
            _listenTask = Task.Run(ListenAsync);
            _progressTimer = new System.Threading.Timer(InterpolateProgress, null, 100, 100);
            Logger.Info("Lyrics bridge listening on ws://127.0.0.1:47839/lyrics");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to start lyrics bridge");
        }
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;

            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException || _cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Lyrics bridge failed while waiting for a connection");
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(context));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        if (!context.Request.IsWebSocketRequest)
        {
            await WriteHealthResponseAsync(context);
            return;
        }

        string? origin = context.Request.Headers["Origin"];
        if (!string.Equals(origin, AllowedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warn("Lyrics bridge refused a WebSocket connection from origin {0}", origin ?? "(none)");
            context.Response.StatusCode = 403;
            context.Response.Close();
            return;
        }

        try
        {
            HttpListenerWebSocketContext wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
            using WebSocket socket = wsContext.WebSocket;
            using SemaphoreSlim sendGate = new(1, 1);
            _clients[socket] = sendGate;
            try
            {
                await ReceiveMessagesAsync(socket, _cts.Token);
            }
            finally
            {
                _clients.TryRemove(socket, out _);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Lyrics bridge websocket connection failed");
        }
    }

    /// <summary>
    /// Sends a JSON payload to every connected Spicetify client.
    /// </summary>
    public void Broadcast(object payload)
    {
        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to serialize lyrics bridge payload");
            return;
        }

        foreach (var (socket, gate) in _clients)
            _ = SendAsync(socket, gate, bytes);
    }

    private async Task SendAsync(WebSocket socket, SemaphoreSlim gate, byte[] bytes)
    {
        try
        {
            await gate.WaitAsync(_cts.Token);
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or WebSocketException)
        {
            // Client went away; the receive loop removes it.
        }
    }

    private static async Task WriteHealthResponseAsync(HttpListenerContext context)
    {
        byte[] body = Encoding.UTF8.GetBytes("{\"ok\":true,\"service\":\"FluentFlyout Lyrics Bridge\"}");
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
    }

    private async Task ReceiveMessagesAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 * 1024];

        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using MemoryStream stream = new();
            WebSocketReceiveResult result;

            do
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                    return;
                }

                if (stream.Length + result.Count > MaxMessageBytes)
                {
                    Logger.Warn("Lyrics bridge closed a connection that sent a message over {0} bytes", MaxMessageBytes);
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "message too big", CancellationToken.None);
                    return;
                }

                stream.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            string json = Encoding.UTF8.GetString(stream.ToArray());
            ApplyMessage(json);
        }
    }

    private void ApplyMessage(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var typeProperty))
                return;

            string? type = typeProperty.GetString();
            if (type is not null && CommandTypes.Contains(type))
            {
                CommandReceived?.Invoke(type, doc.RootElement.Clone());
                return;
            }

            LyricsBridgeState? snapshot = null;
            string? apiTrackId = null;
            int apiGeneration = 0;
            CancellationToken apiCancellationToken = default;

            lock (_stateLock)
            {
                int previousLineIndex = _state.CurrentLineIndex;
                int? previousPositionMs = _state.PositionMs;
                bool? previousIsPlaying = _state.IsPlaying;

                switch (type)
                {
                    case "track":
                        if (ApplyTrackMessage(doc.RootElement))
                        {
                            _trackRequestCts?.Cancel();
                            _trackRequestCts?.Dispose();
                            _trackRequestCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            bool useApi = SpicyApiEnabled;
                            apiTrackId = useApi ? _state.TrackId : null;
                            apiGeneration = ++_trackGeneration;
                            apiCancellationToken = _trackRequestCts.Token;
                            _apiPending = useApi;
                            _apiSucceeded = false;
                            _localOverrideActive = false;
                            _fallbackLyrics = null;
                        }
                        break;
                    case "lyrics":
                        if (string.Equals(GetString(doc.RootElement, "trackId"), _state.TrackId, StringComparison.Ordinal))
                        {
                            bool localOverride = GetBool(doc.RootElement, "localOverride") == true;
                            bool hasLines = doc.RootElement.TryGetProperty("lines", out var lyricLines)
                                && lyricLines.ValueKind == JsonValueKind.Array && lyricLines.GetArrayLength() > 0;
                            if (localOverride && hasLines)
                            {
                                // User-uploaded TTML in Spicy's Local Lyrics DB is
                                // authoritative even if the API answered first.
                                _localOverrideActive = true;
                                _apiPending = false;
                                _apiSucceeded = false;
                                _fallbackLyrics = null;
                                _trackRequestCts?.Cancel();
                                ApplyLyricsMessage(doc.RootElement);
                                Logger.Info("Spicy Local Lyrics DB selected track {0}: sync={1}, lines={2}",
                                    _state.TrackId, _state.SyncType ?? "unknown", _state.Lines.Count);
                            }
                            // Once a local override is active, neither API nor
                            // Spotify/LRCLIB fallback may replace it.
                            else if (!_localOverrideActive && _apiPending)
                                _fallbackLyrics = doc.RootElement.Clone();
                            else if (!_localOverrideActive && !_apiSucceeded)
                                ApplyLyricsMessage(doc.RootElement);
                        }
                        break;
                    case "localLyricsCleared":
                        if (_localOverrideActive && string.Equals(GetString(doc.RootElement, "trackId"), _state.TrackId, StringComparison.Ordinal))
                        {
                            _localOverrideActive = false;
                            _apiSucceeded = false;
                            _apiPending = SpicyApiEnabled;
                            _fallbackLyrics = null;
                            _state.Lines = [];
                            _state.Provider = null;
                            _state.SyncType = null;
                            _trackRequestCts?.Cancel();
                            _trackRequestCts?.Dispose();
                            _trackRequestCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            apiTrackId = _apiPending ? _state.TrackId : null;
                            apiGeneration = ++_trackGeneration;
                            apiCancellationToken = _trackRequestCts.Token;
                        }
                        break;
                    case "progress":
                    case "state":
                        ApplyProgressMessage(doc.RootElement);
                        break;
                    case "error":
                        _state.Error = GetString(doc.RootElement, "message");
                        break;
                }

                _state.UpdatedAt = DateTimeOffset.UtcNow;
                _state.CurrentLineIndex = ResolveCurrentLineIndex(_state);

                bool progressOnly = type is "progress" or "state";
                bool significantClockCorrection = previousPositionMs is int previousPosition
                    && _state.PositionMs is int currentPosition
                    && Math.Abs(currentPosition - previousPosition) > 750;
                if (!progressOnly
                    || _state.CurrentLineIndex != previousLineIndex
                    || _state.IsPlaying != previousIsPlaying
                    || significantClockCorrection)
                {
                    snapshot = _state.Clone();
                }
            }

            if (snapshot is not null)
                StateChanged?.Invoke(this, snapshot);
            if (apiTrackId is not null)
                _ = LoadSpicyLyricsAsync(apiTrackId, apiGeneration, apiCancellationToken);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to apply lyrics bridge message: {0}", json);
        }
    }

    private bool ApplyTrackMessage(JsonElement root)
    {
        string? trackId = GetString(root, "trackId");
        bool changed = !string.Equals(_state.TrackId, trackId, StringComparison.Ordinal);
        if (changed)
        {
            _state.Lines = [];
            _state.CurrentLineIndex = -1;
            _state.Error = null;
            _state.Provider = null;
            _state.SyncType = null;
            _state.Language = null;
        }

        _state.TrackId = trackId;
        _state.Title = GetString(root, "title");
        _state.Artist = GetString(root, "artist");
        _state.Album = GetString(root, "album");
        _state.DurationMs = GetInt(root, "durationMs");
        return changed;
    }

    private async Task LoadSpicyLyricsAsync(string trackId, int generation, CancellationToken cancellationToken)
    {
        SpicyLyricsResult? result = null;
        try
        {
            // Let the Spicetify bridge check the user-owned Local Lyrics DB
            // before consuming an API request for this track.
            await Task.Delay(350, cancellationToken);
            lock (_stateLock)
            {
                if (generation != _trackGeneration || _localOverrideActive)
                    return;
            }
            result = await _spicyApi.GetAsync(trackId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // HttpClient exceptions can include request details. Never log the
            // Authorization header or the environment-provided API key.
            Logger.Warn("Spicy Lyrics API request failed for track {0}: {1}", trackId, ex.GetType().Name);
        }

        LyricsBridgeState? snapshot;
        lock (_stateLock)
        {
            if (generation != _trackGeneration || _localOverrideActive || !string.Equals(_state.TrackId, trackId, StringComparison.Ordinal))
                return;

            _apiPending = false;
            _apiSucceeded = result is not null;
            if (result is not null)
            {
                _state.Lines = result.Lines.Select(line => line.Clone()).ToList();
                NormalizeLineEndTimes(_state.Lines, _state.DurationMs);
                _state.SyncType = result.SyncType;
                _state.Provider = result.Source is null ? "spicy_lyrics" : $"Spicy Lyrics / {result.Source}";
                _state.Error = null;
            }
            else if (_fallbackLyrics is JsonElement fallback)
            {
                ApplyLyricsMessage(fallback);
            }

            _fallbackLyrics = null;
            _state.CurrentLineIndex = ResolveCurrentLineIndex(_state);
            _state.UpdatedAt = DateTimeOffset.UtcNow;
            snapshot = _state.Clone();
        }

        if (result is not null)
            Logger.Info("Spicy Lyrics API loaded track {0}: source={1}, sync={2}, lines={3}",
                trackId, result.Source ?? "unknown", result.SyncType, result.Lines.Count);

        StateChanged?.Invoke(this, snapshot);
    }

    private void ApplyLyricsMessage(JsonElement root)
    {
        string? trackId = GetString(root, "trackId");
        if (!string.IsNullOrWhiteSpace(trackId))
            _state.TrackId = trackId;

        _state.Provider = GetString(root, "provider");
        _state.SyncType = GetString(root, "syncType");
        _state.Language = GetString(root, "language");
        _state.Error = null;

        if (root.TryGetProperty("lines", out var linesElement) && linesElement.ValueKind == JsonValueKind.Array)
        {
            _state.Lines = JsonSerializer.Deserialize<List<LyricsLine>>(linesElement.GetRawText(), SerializerOptions) ?? [];
            _state.Lines.RemoveAll(line => string.IsNullOrWhiteSpace(line.Text));
            LyricsLimits.Apply(_state.Lines);
            _state.Lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            NormalizeLineEndTimes(_state.Lines, _state.DurationMs);
        }
    }

    private static void NormalizeLineEndTimes(List<LyricsLine> lines, int? durationMs)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].EndMs > lines[i].StartMs)
                continue;

            int endMs = i + 1 < lines.Count ? lines[i + 1].StartMs : durationMs ?? 0;
            if (endMs > lines[i].StartMs)
                lines[i].EndMs = endMs;
        }
    }

    private void ApplyProgressMessage(JsonElement root)
    {
        int? nextPositionMs = GetInt(root, "positionMs");
        if (nextPositionMs is int next)
        {
            bool smallBackwardCorrection = _state.PositionMs is int current
                && next < current
                && current - next < 500;
            if (!smallBackwardCorrection)
                _state.PositionMs = next;
        }
        _state.IsPlaying = GetBool(root, "isPlaying");
        _lastInterpolationAt = DateTimeOffset.UtcNow;

        int? currentLineIndex = GetInt(root, "currentLineIndex");
        if (currentLineIndex is >= 0)
            _state.CurrentLineIndex = currentLineIndex.Value;
    }

    private void InterpolateProgress(object? _)
    {
        LyricsBridgeState? snapshot = null;

        lock (_stateLock)
        {
            if (_state.IsPlaying != true || _state.PositionMs is not int positionMs || _state.Lines.Count == 0)
                return;

            int previousLineIndex = _state.CurrentLineIndex;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_lastInterpolationAt == default)
            {
                _lastInterpolationAt = now;
                return;
            }

            int elapsedMs = (int)Math.Clamp((now - _lastInterpolationAt).TotalMilliseconds, 0, 1000);
            if (elapsedMs <= 0)
                return;

            int nextPositionMs = positionMs + elapsedMs;
            if (_state.DurationMs is int durationMs && durationMs > 0)
                nextPositionMs = Math.Min(nextPositionMs, durationMs);

            _state.PositionMs = nextPositionMs;
            _state.CurrentLineIndex = ResolveCurrentLineIndex(_state);
            _state.UpdatedAt = now;
            _lastInterpolationAt = now;
            // The taskbar owns its smooth render clock. Wake WPF only when this timer
            // crosses a lyric boundary; sending a full UI update every 100 ms competes
            // with CompositionTarget.Rendering and creates a visible periodic hitch.
            if (_state.CurrentLineIndex != previousLineIndex)
                snapshot = _state.Clone();
        }

        if (snapshot is not null)
            StateChanged?.Invoke(this, snapshot);
    }

    private static int ResolveCurrentLineIndex(LyricsBridgeState state)
    {
        if (state.Lines.Count == 0)
            return -1;

        int positionMs = state.PositionMs ?? 0;
        int match = -1;
        for (int i = 0; i < state.Lines.Count; i++)
        {
            LyricsLine line = state.Lines[i];
            int end = line.EndMs > line.StartMs ? line.EndMs : (i + 1 < state.Lines.Count ? state.Lines[i + 1].StartMs : int.MaxValue);

            if (positionMs >= line.StartMs && positionMs < end)
                return i;

            if (positionMs >= line.StartMs)
                match = i;
        }

        return match;
    }

    private static string? GetString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var property) && property.ValueKind != JsonValueKind.Null
            ? property.GetString()
            : null;
    }

    private static int? GetInt(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return null;

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int value))
            return value;

        if (property.ValueKind == JsonValueKind.String && int.TryParse(property.GetString(), out value))
            return value;

        return null;
    }

    private static bool? GetBool(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return null;

        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public void Dispose()
    {
        _trackRequestCts?.Cancel();
        _progressTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _progressTimer?.Dispose();
        _progressTimer = null;
        _cts.Cancel();

        try
        {
            if (_listener.IsListening)
                _listener.Stop();

            _listener.Close();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to stop lyrics bridge cleanly");
        }

        _cts.Dispose();
        _trackRequestCts?.Dispose();
        _spicyApi.Dispose();
    }
}

public sealed class LyricsBridgeState
{
    public string? TrackId { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public int? DurationMs { get; set; }
    public string? Provider { get; set; }
    public string? SyncType { get; set; }
    public string? Language { get; set; }
    public int? PositionMs { get; set; }
    public bool? IsPlaying { get; set; }
    public int CurrentLineIndex { get; set; } = -1;
    public string? Error { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<LyricsLine> Lines { get; set; } = [];

    public LyricsLine? CurrentLine => CurrentLineIndex >= 0 && CurrentLineIndex < Lines.Count ? Lines[CurrentLineIndex] : null;
    public LyricsLine? PreviousLine => CurrentLineIndex > 0 && CurrentLineIndex - 1 < Lines.Count ? Lines[CurrentLineIndex - 1] : null;
    public LyricsLine? NextLine => CurrentLineIndex >= 0 && CurrentLineIndex + 1 < Lines.Count ? Lines[CurrentLineIndex + 1] : null;

    public LyricsBridgeState Clone()
    {
        return new LyricsBridgeState
        {
            TrackId = TrackId,
            Title = Title,
            Artist = Artist,
            Album = Album,
            DurationMs = DurationMs,
            Provider = Provider,
            SyncType = SyncType,
            Language = Language,
            PositionMs = PositionMs,
            IsPlaying = IsPlaying,
            CurrentLineIndex = CurrentLineIndex,
            Error = Error,
            UpdatedAt = UpdatedAt,
            Lines = Lines.Select(line => line.Clone()).ToList()
        };
    }
}

/// <summary>
/// Bounds on lyrics from the bridge or the API, so one bad payload cannot make
/// the taskbar widget lay out an enormous line on the UI thread.
/// </summary>
internal static class LyricsLimits
{
    public const int MaxLines = 2000;
    public const int MaxLineLength = 500;
    public const int MaxWordsPerLine = 500;

    public static void Apply(List<LyricsLine> lines)
    {
        lines.RemoveAll(line => line.Text.Length > MaxLineLength
            || line.Words is { Count: > MaxWordsPerLine });
        if (lines.Count > MaxLines)
            lines.RemoveRange(MaxLines, lines.Count - MaxLines);
    }
}

public sealed class LyricsLine
{
    public int StartMs { get; set; }
    public int EndMs { get; set; }
    public string Text { get; set; } = string.Empty;
    public List<LyricsWord>? Words { get; set; }

    public LyricsLine Clone()
    {
        return new LyricsLine
        {
            StartMs = StartMs,
            EndMs = EndMs,
            Text = Text,
            Words = Words?.Select(word => word.Clone()).ToList()
        };
    }
}

public sealed class LyricsWord
{
    public int StartMs { get; set; }
    public int EndMs { get; set; }
    public string Text { get; set; } = string.Empty;

    public LyricsWord Clone()
    {
        return new LyricsWord
        {
            StartMs = StartMs,
            EndMs = EndMs,
            Text = Text
        };
    }
}
