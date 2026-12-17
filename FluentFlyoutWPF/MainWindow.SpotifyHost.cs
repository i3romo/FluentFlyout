// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes.Services;
using FluentFlyoutWPF.ViewModels;
using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace FluentFlyoutWPF;

/// <summary>
/// Lets FluentFlyout follow Spotify: FluentFlyoutSpotifyWatcher.exe (started by a
/// per-user logon scheduled task) starts it when Spotify starts, the Spicetify extension edits
/// the lyrics settings over the lyrics bridge, and closing Spotify exits FluentFlyout.
/// Spotify itself cannot launch programs; it blocks custom URL schemes.
/// </summary>
public partial class MainWindow
{
    private enum SpotifyLaunchAction { None, Start }

    private const string LegacyProtocolKey = "Software\\Classes\\fluentflyout";
    private const string StartupRunKey = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
    private const string StartupApprovedRunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\Run";
    private const string WatcherRunValue = "FluentFlyoutSpotifyWatcher";
    private const string WatcherTaskName = "FluentFlyoutSpotifyWatcher";
    private const string WatcherExeName = "FluentFlyoutSpotifyWatcher.exe";
    private const string WatcherMutexName = "FluentFlyoutSpotifyWatcher";
    private const string WatcherExitEventName = "FluentFlyoutSpotifyWatcher_Exit";

    /// <summary>
    /// Settings the Spotify panel may read and change. Anything else is rejected.
    /// </summary>
    private static readonly Dictionary<string, (Func<UserSettings, bool> Get, Action<UserSettings, bool> Set)> SpotifySettings = new()
    {
        ["LyricsBridgeEnabled"] = (s => s.LyricsBridgeEnabled, (s, v) => s.LyricsBridgeEnabled = v),
        ["LyricsShowInTaskbar"] = (s => s.LyricsShowInTaskbar, (s, v) => s.LyricsShowInTaskbar = v),
        ["LyricsShowInMediaFlyout"] = (s => s.LyricsShowInMediaFlyout, (s, v) => s.LyricsShowInMediaFlyout = v),
        ["LyricsCurrentLineOnly"] = (s => s.LyricsCurrentLineOnly, (s, v) => s.LyricsCurrentLineOnly = v),
        ["LyricsKaraokeEnabled"] = (s => s.LyricsKaraokeEnabled, (s, v) => s.LyricsKaraokeEnabled = v),
        ["LyricsSpicyApiEnabled"] = (s => s.LyricsSpicyApiEnabled, (s, v) => s.LyricsSpicyApiEnabled = v),
        ["LaunchWithSpotify"] = (s => s.LaunchWithSpotify, (s, v) => s.LaunchWithSpotify = v),
        ["NIconHide"] = (s => s.NIconHide, (s, v) => s.NIconHide = v),
    };

    private System.Threading.Timer? _spotifyLifetimeTimer;
    private bool _spotifySeen;
    private int _spotifyMissingChecks;
    private bool _launchedBySpotify;
    private UserSettings? _observedSettings;
    private string? _lastBroadcastLyricsStatus;

    private static SpotifyLaunchAction ParseSpotifyLaunchAction(string[] args)
    {
        // The watcher passes --spotify when Spotify starts.
        return args.Skip(1).Any(arg => string.Equals(arg, "--spotify", StringComparison.OrdinalIgnoreCase))
            ? SpotifyLaunchAction.Start
            : SpotifyLaunchAction.None;
    }

    private void InitializeSpotifyHost(SpotifyLaunchAction launchAction)
    {
        _launchedBySpotify = launchAction != SpotifyLaunchAction.None;
        _spotifySeen = _launchedBySpotify;

        _lyricsBridgeService.CommandReceived += LyricsBridgeService_CommandReceived;
        ObserveSettings(SettingsManager.Current);

        _spotifyLifetimeTimer = new System.Threading.Timer(CheckSpotifyLifetime, null, 3000, 3000);

        Logger.Info("Spotify host ready (launchedBySpotify={0}, launchWithSpotify={1})",
            _launchedBySpotify, SettingsManager.Current.LaunchWithSpotify);
    }

    private void ObserveSettings(UserSettings settings)
    {
        if (ReferenceEquals(_observedSettings, settings))
            return;

        if (_observedSettings is not null)
            _observedSettings.PropertyChanged -= ObservedSettings_PropertyChanged;

        _observedSettings = settings;
        settings.PropertyChanged += ObservedSettings_PropertyChanged;
    }

    private void ObservedSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not null && SpotifySettings.ContainsKey(e.PropertyName))
            BroadcastSpotifySettings();
    }

    /// <summary>
    /// Puts sign-in startup in line with LaunchWithSpotify: either a logon scheduled
    /// task starts the watcher (and FluentFlyout follows Spotify), or FluentFlyout
    /// itself starts from the Run key when its own Startup setting is on.
    /// Runs schtasks.exe, so call it off the UI thread.
    /// </summary>
    private static void ApplySpotifyLaunchMode()
    {
        RemoveLegacyProtocol();

        bool launchWithSpotify = SettingsManager.Current.LaunchWithSpotify;
        string? exePath = Environment.ProcessPath;
        string? watcherPath = exePath is null ? null : Path.Combine(Path.GetDirectoryName(exePath)!, WatcherExeName);
        bool watcherAvailable = watcherPath is not null && File.Exists(watcherPath);
        if (launchWithSpotify && !watcherAvailable)
            Logger.Warn("{0} is missing next to FluentFlyout.exe; falling back to normal startup", WatcherExeName);
        bool useWatcher = launchWithSpotify && watcherAvailable;

        try
        {
            // The watcher's old Run entry: this Windows build skipped it at sign-in
            // even when marked enabled, so the scheduled task replaces it.
            using (RegistryKey? approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKey, true))
                approved?.DeleteValue(WatcherRunValue, false);

            using RegistryKey? run = Registry.CurrentUser.OpenSubKey(StartupRunKey, true);
            if (run is not null)
            {
                run.DeleteValue(WatcherRunValue, false);
                if (useWatcher)
                    run.DeleteValue("FluentFlyout", false);
                else if (SettingsManager.Current.Startup && exePath is not null)
                    run.SetValue("FluentFlyout", exePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to update the Windows startup list");
        }

        if (useWatcher)
            RegisterWatcherTask(watcherPath!);
        else
            UnregisterWatcherTask();

        if (useWatcher)
            StartWatcher(watcherPath!);
        else
            StopWatcher();
    }

    /// <summary>
    /// Registers a per-user "at log on" scheduled task that starts the watcher. A
    /// standard user may create this for their own account; no elevation is needed.
    /// Skipped when the existing task already points at this watcher.
    /// </summary>
    private static void RegisterWatcherTask(string watcherPath)
    {
        string escapedPath = SecurityElement.Escape(watcherPath);
        var (queryCode, existing) = RunSchtasks($"/Query /TN \"{WatcherTaskName}\" /XML");
        if (queryCode == 0 && existing.Contains($"<Command>{escapedPath}</Command>", StringComparison.OrdinalIgnoreCase))
            return;

        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts FluentFlyout when Spotify starts.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals>
                <Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>{escapedPath}</Command></Exec></Actions>
            </Task>
            """;

        string xmlPath = Path.Combine(Path.GetTempPath(), $"FluentFlyoutSpotifyWatcher-{Environment.ProcessId}.xml");
        try
        {
            File.WriteAllText(xmlPath, xml, Encoding.Unicode);
            var (code, output) = RunSchtasks($"/Create /TN \"{WatcherTaskName}\" /XML \"{xmlPath}\" /F");
            if (code == 0)
                Logger.Info("Registered logon task for the Spotify watcher");
            else
                Logger.Warn("Failed to register logon task for the Spotify watcher (exit {0}): {1}", code, output.Trim());
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to register logon task for the Spotify watcher");
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    private static void UnregisterWatcherTask()
    {
        var (queryCode, _) = RunSchtasks($"/Query /TN \"{WatcherTaskName}\"");
        if (queryCode != 0)
            return;

        var (code, output) = RunSchtasks($"/Delete /TN \"{WatcherTaskName}\" /F");
        if (code == 0)
            Logger.Info("Removed logon task for the Spotify watcher");
        else
            Logger.Warn("Failed to remove logon task for the Spotify watcher (exit {0}): {1}", code, output.Trim());
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                return (-1, "timed out");
            }
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static void StartWatcher(string watcherPath)
    {
        try
        {
            if (Mutex.TryOpenExisting(WatcherMutexName, out Mutex? running))
            {
                running.Dispose();
                return;
            }

            using Process? _ = Process.Start(new ProcessStartInfo(watcherPath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(watcherPath),
            });
            Logger.Info("Started Spotify watcher");
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to start Spotify watcher");
        }
    }

    private static void StopWatcher()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(WatcherExitEventName, out EventWaitHandle? exitEvent))
            {
                using (exitEvent)
                    exitEvent.Set();
                Logger.Info("Stopped Spotify watcher");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to stop Spotify watcher");
        }
    }

    /// <summary>
    /// An earlier build registered fluentflyout:// for Spotify to call. Spotify blocks
    /// custom schemes, so remove that dead registration if it points at FluentFlyout.
    /// </summary>
    private static void RemoveLegacyProtocol()
    {
        try
        {
            using (RegistryKey? command = Registry.CurrentUser.OpenSubKey(LegacyProtocolKey + "\\shell\\open\\command"))
            {
                if (command?.GetValue(string.Empty) is not string value
                    || !value.Contains("FluentFlyout.exe", StringComparison.OrdinalIgnoreCase))
                    return;
            }

            Registry.CurrentUser.DeleteSubKeyTree(LegacyProtocolKey, false);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to remove the legacy fluentflyout:// registration");
        }
    }

    private void CheckSpotifyLifetime(object? _)
    {
        bool running;
        try
        {
            Process[] processes = Process.GetProcessesByName("Spotify");
            running = processes.Length > 0;
            foreach (Process process in processes)
                process.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to check for Spotify");
            return;
        }

        if (running)
        {
            _spotifySeen = true;
            _spotifyMissingChecks = 0;
            return;
        }

        // Only exit after Spotify was seen, so starting the exe by hand still works.
        // Two misses (~6 s) ride out Spotify restarting itself, e.g. after an update.
        if (!_spotifySeen || !SettingsManager.Current.LaunchWithSpotify || ++_spotifyMissingChecks < 2)
            return;

        _spotifyLifetimeTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        Logger.Info("Spotify closed; exiting FluentFlyout");
        Dispatcher.BeginInvoke(QuitApplication);
    }

    private void QuitApplication()
    {
        try
        {
            _spotifyLifetimeTimer?.Dispose();
            _spotifyLifetimeTimer = null;
            CleanupResources();
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private void LyricsBridgeService_CommandReceived(string type, JsonElement message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            switch (type)
            {
                case "hello":
                case "getSettings":
                    _lastBroadcastLyricsStatus = null;
                    BroadcastSpotifySettings();
                    BroadcastLyricsStatus(_lyricsBridgeService.Current);
                    break;

                case "setSetting":
                    ApplySpotifySetting(message);
                    break;

                case "openSettings":
                    SettingsWindow.ShowInstance();
                    break;

                case "quit":
                    Logger.Info("Quit requested from Spotify");
                    QuitApplication();
                    break;
            }
        });
    }

    private void ApplySpotifySetting(JsonElement message)
    {
        string? key = message.TryGetProperty("key", out var keyElement) && keyElement.ValueKind == JsonValueKind.String
            ? keyElement.GetString()
            : null;

        if (key is null || !SpotifySettings.TryGetValue(key, out var accessor)
            || !message.TryGetProperty("value", out var valueElement)
            || valueElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            Logger.Warn("Rejected setting from Spotify: {0}", key ?? "(none)");
            BroadcastSpotifySettings();
            return;
        }

        bool value = valueElement.GetBoolean();
        UserSettings settings = SettingsManager.Current;
        if (accessor.Get(settings) != value)
            accessor.Set(settings, value); // persisted by UserSettings' own save-on-change

        if (key == "NIconHide")
            nIcon.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        else if (key == "LaunchWithSpotify")
            Task.Run(ApplySpotifyLaunchMode);

        // Re-render lyrics so display toggles take effect immediately.
        UpdateLyricsUi(_lyricsBridgeService.Current);
        UpdateUILayout();
        BroadcastSpotifySettings();
    }

    private void BroadcastSpotifySettings()
    {
        UserSettings settings = SettingsManager.Current;
        _lyricsBridgeService.Broadcast(new
        {
            type = "settings",
            values = SpotifySettings.ToDictionary(pair => pair.Key, pair => pair.Value.Get(settings)),
            app = new
            {
                version = settings.LastKnownVersion,
                spicyKeyConfigured = SpicyLyricsApiClient.HasApiKey,
                launchedBySpotify = _launchedBySpotify,
            },
        });
    }

    private void BroadcastLyricsStatus(LyricsBridgeState state)
    {
        string status = $"{state.TrackId}|{state.Provider}|{state.SyncType}|{state.Lines.Count}";
        if (status == _lastBroadcastLyricsStatus)
            return;

        _lastBroadcastLyricsStatus = status;
        _lyricsBridgeService.Broadcast(new
        {
            type = "lyricsStatus",
            trackId = state.TrackId,
            provider = state.Provider,
            syncType = state.SyncType,
            lineCount = state.Lines.Count,
        });
    }
}
