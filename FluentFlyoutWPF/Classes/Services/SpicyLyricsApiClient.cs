// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Text.Json;

namespace FluentFlyoutWPF.Classes.Services;

internal sealed class SpicyLyricsApiClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset Expires, SpicyLyricsResult? Result)> _cache = [];
    private DateTimeOffset _nextRequestAt;
    private DateTimeOffset _rateLimitedUntil;

    /// <summary>
    /// Whether a Spicy Lyrics key is available. Reports presence only, never the value.
    /// </summary>
    public static bool HasApiKey =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FLUENTFLYOUT_SPICY_CLIENT_KEY"))
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("spice"));

    public async Task<SpicyLyricsResult?> GetAsync(string trackId, CancellationToken cancellationToken)
    {
        if (trackId.Length != 22 || !trackId.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
            return null;

        // A distributed build can use a publishable sl_pk_ client key. The local
        // development secret is read only at runtime and never persisted or logged.
        string? key = Environment.GetEnvironmentVariable("FLUENTFLYOUT_SPICY_CLIENT_KEY");
        if (string.IsNullOrWhiteSpace(key))
            key = Environment.GetEnvironmentVariable("spice");
        if (string.IsNullOrWhiteSpace(key))
            return null;

        await _requestGate.WaitAsync(cancellationToken);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_cache.TryGetValue(trackId, out var cached) && cached.Expires > now)
                return cached.Result;

            if (_rateLimitedUntil > now)
                return null;

            if (_nextRequestAt > now)
                await Task.Delay(_nextRequestAt - now, cancellationToken);

            using HttpRequestMessage request = new(HttpMethod.Get, $"https://api.spicylyrics.org/v1/lyrics/{trackId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            // Reserve a 1.2-second slot even when the request fails. Progress
            // updates never call this method; only a new Spotify track does.
            _nextRequestAt = DateTimeOffset.UtcNow.AddMilliseconds(1200);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                TimeSpan retry = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30);
                _rateLimitedUntil = DateTimeOffset.UtcNow.Add(retry > TimeSpan.Zero ? retry : TimeSpan.FromSeconds(30));
                return null;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Remember(trackId, null, TimeSpan.FromMinutes(5));
                return null;
            }

            if (!response.IsSuccessStatusCode)
                return null;

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            SpicyLyricsResult? result = Parse(document.RootElement);
            if (result is not null)
                Remember(trackId, result, TimeSpan.FromHours(1));
            return result;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private void Remember(string trackId, SpicyLyricsResult? result, TimeSpan ttl)
    {
        if (_cache.Count >= 64)
            _cache.Remove(_cache.Keys.First());
        _cache[trackId] = (DateTimeOffset.UtcNow.Add(ttl), result);
    }

    private static SpicyLyricsResult? Parse(JsonElement root)
    {
        if (!TryObject(root, "Body", out var body) || !TryArray(body, "Content", out var content))
            return null;

        string? type = Text(body, "Type");
        if (type is not ("Syllable" or "Line"))
            return null;

        List<LyricsLine> lines = [];
        foreach (JsonElement entry in content.EnumerateArray())
        {
            if (Text(entry, "Type") is string entryType && entryType != "Vocal")
                continue;

            LyricsLine? line = type == "Syllable" ? ParseSyllableLine(entry) : ParseLine(entry);
            if (line is not null)
                lines.Add(line);
        }

        LyricsLimits.Apply(lines);
        if (lines.Count == 0)
            return null;

        lines.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        for (int i = 0; i < lines.Count - 1; i++)
            if (lines[i].EndMs <= lines[i].StartMs)
                lines[i].EndMs = lines[i + 1].StartMs;

        return new SpicyLyricsResult(lines, type == "Syllable" ? "SYLLABLE_SYNCED" : "LINE_SYNCED", Text(body, "source"));
    }

    private static LyricsLine? ParseLine(JsonElement entry)
    {
        int? start = Milliseconds(entry, "StartTime");
        string? text = Text(entry, "Text")?.Trim();
        if (start is null || string.IsNullOrWhiteSpace(text) || text.Split('\n').Count(s => !string.IsNullOrWhiteSpace(s)) > 2)
            return null;
        return new LyricsLine { StartMs = start.Value, EndMs = Milliseconds(entry, "EndTime") ?? 0, Text = text };
    }

    private static LyricsLine? ParseSyllableLine(JsonElement entry)
    {
        if (!TryObject(entry, "Lead", out var lead) || !TryArray(lead, "Syllables", out var syllables))
            return null;

        List<LyricsWord> words = [];
        List<string> parts = [];
        bool previousPartOfWord = false;
        foreach (JsonElement syllable in syllables.EnumerateArray())
        {
            string? text = Text(syllable, "Text");
            int? start = Milliseconds(syllable, "StartTime");
            if (string.IsNullOrWhiteSpace(text) || start is null)
                continue;

            parts.Add((parts.Count > 0 && !previousPartOfWord ? " " : "") + text);
            words.Add(new LyricsWord { StartMs = start.Value, EndMs = Milliseconds(syllable, "EndTime") ?? start.Value, Text = text });
            previousPartOfWord = Boolean(syllable, "IsPartOfWord");
        }

        int? lineStart = Milliseconds(lead, "StartTime") ?? words.FirstOrDefault()?.StartMs;
        if (lineStart is null || words.Count == 0)
            return null;
        return new LyricsLine
        {
            StartMs = lineStart.Value,
            EndMs = Milliseconds(lead, "EndTime") ?? words[^1].EndMs,
            Text = string.Concat(parts).Trim(),
            Words = words
        };
    }

    private static bool TryObject(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryArray(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool Boolean(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static int? Milliseconds(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
            return null;
        double seconds;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out seconds) ||
            value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out seconds))
            return double.IsFinite(seconds) && seconds >= 0 && seconds <= int.MaxValue / 1000d
                ? (int)Math.Round(seconds * 1000) : null;
        return null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _requestGate.Dispose();
    }
}

internal sealed record SpicyLyricsResult(List<LyricsLine> Lines, string SyncType, string? Source);
