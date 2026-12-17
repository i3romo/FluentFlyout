// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

// Starts FluentFlyout when Spotify starts. FluentFlyout itself exits when Spotify
// closes, so together they make FluentFlyout follow Spotify's lifetime.
//
// Spotify cannot launch external programs (it blocks custom URL schemes), so this
// tiny process runs from the Windows startup list instead. It has no window and
// checks for Spotify every two seconds.

using System.Diagnostics;

const string WatcherMutexName = "FluentFlyoutSpotifyWatcher";
const string ExitEventName = "FluentFlyoutSpotifyWatcher_Exit";
const string FluentFlyoutMutexName = "FluentFlyout";
TimeSpan pollInterval = TimeSpan.FromSeconds(2);
// After Spotify starts, keep trying this long. Covers a quick Spotify restart,
// where the previous FluentFlyout is still shutting down when Spotify returns.
TimeSpan launchWindow = TimeSpan.FromSeconds(15);

string logPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluentFlyout", "spotify-watcher.log");

using Mutex singleInstance = new(true, WatcherMutexName, out bool isFirstInstance);
if (!isFirstInstance)
    return;

// FluentFlyout signals this when "Run with Spotify" is turned off.
using EventWaitHandle exitRequested = new(false, EventResetMode.ManualReset, ExitEventName);

string fluentFlyoutPath = Path.Combine(AppContext.BaseDirectory, "FluentFlyout.exe");
bool spotifyWasRunning = false;
DateTime? launchUntil = null;
Log($"watcher started (pid {Environment.ProcessId})");

do
{
    bool spotifyRunning = IsProcessRunning("Spotify");

    if (spotifyRunning && !spotifyWasRunning)
    {
        Log("Spotify started");
        launchUntil = DateTime.UtcNow + launchWindow;
    }
    else if (!spotifyRunning && spotifyWasRunning)
    {
        Log("Spotify closed");
        launchUntil = null;
    }

    // Launch at most once per Spotify start. If FluentFlyout is still running (or
    // still exiting from the previous Spotify session), wait within the window.
    // After that, leave it alone so "Quit FluentFlyout" keeps it closed.
    if (launchUntil is DateTime until && spotifyRunning)
    {
        if (DateTime.UtcNow > until)
        {
            launchUntil = null;
        }
        else if (!IsFluentFlyoutRunning())
        {
            launchUntil = null;
            Launch();
        }
    }

    spotifyWasRunning = spotifyRunning;
}
while (!exitRequested.WaitOne(pollInterval));

Log("watcher stopped");

void Launch()
{
    if (!File.Exists(fluentFlyoutPath))
    {
        Log($"FluentFlyout.exe not found: {fluentFlyoutPath}");
        return;
    }

    try
    {
        using Process? process = Process.Start(new ProcessStartInfo(fluentFlyoutPath, "--spotify")
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        });
        Log($"started FluentFlyout (pid {process?.Id})");
    }
    catch (Exception ex)
    {
        Log($"failed to start FluentFlyout: {ex.GetType().Name}: {ex.Message}");
    }
}

void Log(string message)
{
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var info = new FileInfo(logPath);
        if (info.Exists && info.Length > 256 * 1024)
            info.Delete();
        File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
    }
    catch
    {
        // Logging must never stop the watcher.
    }
}

static bool IsProcessRunning(string name)
{
    Process[] processes = Process.GetProcessesByName(name);
    foreach (Process process in processes)
        process.Dispose();
    return processes.Length > 0;
}

static bool IsFluentFlyoutRunning()
{
    if (!Mutex.TryOpenExisting(FluentFlyoutMutexName, out Mutex? mutex))
        return false;
    mutex.Dispose();
    return true;
}
