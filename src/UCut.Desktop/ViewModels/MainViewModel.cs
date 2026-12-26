using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using UCut.App;
using UCut.Settings;

namespace UCut.Desktop.ViewModels;

/// <summary>The window: pages, the one running job (with progress and cancel), Aitum watching, live log.</summary>
internal sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _ui;
    private DateTime _lastLibraryRefresh;
    private bool _libraryRefreshQueued;
    private string _page = "library";
    private CancellationTokenSource? _jobCts;
    private CancellationTokenSource? _watchCts;
    private bool _jobRunning;
    private string _jobTitle = "";
    private string _jobDetail = "";
    private double _jobProgress;
    private bool _isWatching;
    private string _toolWarning = "";
    private bool _autoInstallTried;

    public MainViewModel(string settingsPath, IDialogs dialogs, Dispatcher ui)
    {
        SettingsPath = settingsPath;
        Dialogs = dialogs;
        _ui = ui;
        Log = new RunLog();
        Log.Line += line => _ = _ui.BeginInvoke(() => LogPage?.Add(line));
        UCut.Media.Gentle.ModeChanged += gentle => Log.Write(gentle
            ? "Du bist wieder am PC: UClip arbeitet leise im Hintergrund weiter."
            : "Niemand am PC: UClip arbeitet jetzt mit voller Kraft.");

        var settings = UCutEngine.LoadOrCreateSettings(settingsPath, out var created);
        Engine = CreateEngine(settings);
        if (created)
        {
            Log.Write($"Einstellungen angelegt: {settingsPath}");
        }

        LogPage = new LogViewModel(this);
        Library = new LibraryViewModel(this);
        CutRoom = new CutRoomViewModel(this);
        Import = new ImportViewModel(this);
        Twitch = new TwitchViewModel(this);
        Settings = new SettingsViewModel(this);
        Tablet = new UCut.Tablet.TabletServer(() => Engine.Settings);
        Tablet.ClipsChanged += () => _ui.BeginInvoke(() => Library.Refresh(rebind: true));
        Sound.Current.Volume = Engine.Settings.Volume;
        var saveVolume = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(1) };
        saveVolume.Tick += (_, _) =>
        {
            saveVolume.Stop();
            SaveVolume();
        };
        Sound.Current.Changed += () =>
        {
            // Saved a moment after the slider stops moving, not on every step.
            saveVolume.Stop();
            saveVolume.Start();
        };
        _ = _ui.BeginInvoke(() => _ = ApplyTabletAsync(), DispatcherPriority.Background);
        if (Engine.Settings.AutoWatch)
        {
            // "Auto" was on last time: on again, and Aitum clips made in between are caught up.
            _ = _ui.BeginInvoke(() => IsWatching = true, DispatcherPriority.Background);
        }

        NavigateCommand = new RelayCommand(p => Page = p?.ToString() ?? "library");
        CancelJobCommand = new RelayCommand(_ => _jobCts?.Cancel(), _ => JobRunning);
        ToggleWatchCommand = new RelayCommand(_ => IsWatching = !IsWatching);
    }

    public string SettingsPath { get; }
    public IDialogs Dialogs { get; }
    public RunLog Log { get; }
    public UCutEngine Engine { get; private set; }

    public LibraryViewModel Library { get; }
    public CutRoomViewModel CutRoom { get; }
    public ImportViewModel Import { get; }
    public TwitchViewModel Twitch { get; }
    public SettingsViewModel Settings { get; }
    public UCut.Tablet.TabletServer Tablet { get; }

    private string _tabletStatus = "Aus.";

    /// <summary>What the settings page shows about the tablet connection (address and code).</summary>
    public string TabletStatus { get => _tabletStatus; private set => Set(ref _tabletStatus, value); }

    /// <summary>The tick in the settings: saved and applied right away (no "Speichern" needed).</summary>
    public void SetTabletEnabled(bool on)
    {
        Engine.Settings.Tablet.Enabled = on;
        try
        {
            var saved = SettingsStore.Load(SettingsPath);
            saved.Tablet.Enabled = on;
            SettingsStore.Save(saved, SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
        }

        TabletStatus = on ? "Wird eingeschaltet …" : TabletStatus;
        _ = ApplyTabletAsync();
    }

    /// <summary>Starts, restarts or stops the tablet connection to match the settings.</summary>
    public async Task ApplyTabletAsync()
    {
        var t = Engine.Settings.Tablet;
        if (!t.Enabled)
        {
            await Tablet.StopAsync();
            TabletStatus = "Aus. Haken bei „Tablet-App erlauben“ setzen, dann geht es sofort an.";
            return;
        }

        if (t.Code.Length != 6)
        {
            t.Code = UCut.Tablet.TabletServer.NewCode();
            try
            {
                var saved = SettingsStore.Load(SettingsPath);
                saved.Tablet.Code = t.Code;
                SettingsStore.Save(saved, SettingsPath);
                Settings.ReloadCommand.Execute(null);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                Log.Write($"Tablet-Code nicht gespeichert: {ex.Message}");
            }
        }

        if (Tablet.Running && Tablet.Port == t.Port && Tablet.Code == t.Code)
        {
            return;
        }

        try
        {
            await Tablet.StartAsync(t.Port, t.Code);
            var addresses = UCut.Tablet.TabletServer.LocalAddresses();
            var where = addresses.Count == 0 ? $"Port {t.Port}" : string.Join(" oder ", addresses.Select(a => $"{a}:{t.Port}"));
            TabletStatus = $"An. Die Tablet-App findet den PC von selbst (sonst Adresse eingeben: {where}). Code: {t.Code}";
            Log.Write($"Tablet-Verbindung an: {where}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TabletStatus = $"Ging nicht an: {ex.Message} (anderen Port eintragen und speichern?)";
            Log.Write($"Tablet-Verbindung: {ex.Message}");
        }
    }
    public LogViewModel LogPage { get; }

    public RelayCommand NavigateCommand { get; }
    public RelayCommand CancelJobCommand { get; }
    public RelayCommand ToggleWatchCommand { get; }

    public string Version => typeof(UCutEngine).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>library, cutroom, import, twitch, settings, log</summary>
    public string Page
    {
        get => _page;
        set
        {
            if (Set(ref _page, value))
            {
                OnPropertyChanged(nameof(CurrentPage));
            }
        }
    }

    public object CurrentPage => Page switch
    {
        "cutroom" => CutRoom,
        "import" => Import,
        "twitch" => Twitch,
        "settings" => Settings,
        "log" => LogPage,
        _ => Library,
    };

    public bool JobRunning { get => _jobRunning; private set => Set(ref _jobRunning, value); }
    public string JobTitle { get => _jobTitle; private set => Set(ref _jobTitle, value); }
    public string JobDetail { get => _jobDetail; private set => Set(ref _jobDetail, value); }
    public double JobProgress { get => _jobProgress; private set => Set(ref _jobProgress, value); }

    /// <summary>"läuft seit 12:04 · noch etwa 25 Min.", updated every second.</summary>
    public string JobTime { get => _jobTime; private set => Set(ref _jobTime, value); }
    private string _jobTime = "";
    public string ToolWarning { get => _toolWarning; private set => Set(ref _toolWarning, value); }

    public bool IsWatching
    {
        get => _isWatching;
        set
        {
            if (value == _isWatching)
            {
                return;
            }

            if (value)
            {
                StartWatching();
            }
            else
            {
                _watchCts?.Cancel();
            }

            RememberAutoWatch(value && _isWatching);
        }
    }

    public string WatchFolder => Engine.Settings.WatchFolder;

    private UCutEngine CreateEngine(UCutSettings settings)
    {
        var engine = new UCutEngine(settings, Log);
        engine.ClipFinished += r => _ = _ui.BeginInvoke(QueueLibraryRefresh);
        return engine;
    }

    /// <summary>
    /// Refreshes the gallery after a finished clip, but at most every 20 seconds: with a thousand clips in a row,
    /// rebuilding the whole gallery after each one made UCut slower and slower.
    /// </summary>
    public void QueueLibraryRefresh()
    {
        if (_libraryRefreshQueued)
        {
            return;
        }

        var wait = TimeSpan.FromSeconds(20) - (DateTime.UtcNow - _lastLibraryRefresh);
        if (wait <= TimeSpan.Zero)
        {
            _lastLibraryRefresh = DateTime.UtcNow;
            Library?.Refresh();
            return;
        }

        _libraryRefreshQueued = true;
        _ = Task.Delay(wait).ContinueWith(_ => _ui.BeginInvoke(() =>
        {
            _libraryRefreshQueued = false;
            _lastLibraryRefresh = DateTime.UtcNow;
            Library?.Refresh();
        }), TaskScheduler.Default);
    }

    /// <summary>After the settings were saved: new engine with the new values.</summary>
    public void ReloadEngine()
    {
        var watching = IsWatching;
        _watchCts?.Cancel();
        var old = Engine;
        Engine = CreateEngine(SettingsStore.Load(SettingsPath));
        old.Dispose();
        OnPropertyChanged(nameof(Engine));
        OnPropertyChanged(nameof(WatchFolder));
        OnPropertyChanged(nameof(LogoOn));
        OnPropertyChanged(nameof(MusicOn));
        Library.Refresh();
        _ = CheckToolsAsync();
        _ = ApplyTabletAsync();
        if (watching)
        {
            _ui.BeginInvoke(StartWatching, DispatcherPriority.Background);
        }
    }

    private bool _oldClipsTagged;

    /// <summary>Once per start, in the background: older clips get title and hashtags into the video file.</summary>
    private async Task TagOldClipsAsync()
    {
        var ffmpeg = Engine.Settings.FfmpegPath;
        var folder = Engine.Settings.OutputFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            var n = await Task.Run(() => UCut.Metadata.VideoTags.TagOldClipsAsync(ffmpeg, folder, msg => _ui.BeginInvoke(() => Log.Write(msg))));
            if (n > 0)
            {
                Log.Write($"Titel und Hashtags in {n} ältere Clips geschrieben (steht jetzt auch in den Video-Eigenschaften).");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Write($"Titel/Hashtags für ältere Clips: {ex.Message}");
        }
    }

    public async Task CheckToolsAsync()
    {
        var t = await Engine.CheckToolsAsync();
        var missing = new List<string>();
        if (!t.Ffmpeg)
        {
            missing.Add("ffmpeg fehlt (wird zum Schneiden gebraucht)");
        }

        if (!t.YtDlp)
        {
            missing.Add("yt-dlp fehlt (nur für Twitch-Clips)");
        }

        ToolWarning = string.Join(" · ", missing);
        Settings.UpdateTools(t);
        if (t.Ffmpeg && !_oldClipsTagged)
        {
            _oldClipsTagged = true;
            _ = TagOldClipsAsync();
        }

        if (missing.Count == 0 || UseDownloadedTools())
        {
            return;
        }

        if (AutoInstallTools && !_autoInstallTried)
        {
            // Nobody should have to install ffmpeg or yt-dlp by hand: fetch them once, in the background.
            _autoInstallTried = true;
            await InstallToolsAsync(!t.Ffmpeg, !t.YtDlp);
        }
    }

    /// <summary>Off in the self-test, so CI never downloads anything.</summary>
    public bool AutoInstallTools { get; set; } = true;

    /// <summary>Downloads the missing programs into %LOCALAPPDATA%\UCut\tools and points the settings at them.</summary>
    public Task InstallToolsAsync(bool ffmpeg, bool ytDlp)
    {
        var installer = new ToolInstaller(new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan }, ToolInstaller.DefaultFolder);
        var names = string.Join(" und ", new[] { ffmpeg ? "ffmpeg" : null, ytDlp ? "yt-dlp" : null }.Where(n => n is not null));
        Log.Write($"{names} fehlt, wird automatisch heruntergeladen ...");
        return RunJobAsync($"{names} wird eingerichtet (einmalig)", async (progress, ct) =>
        {
            var p = new Progress<(string Step, double Share)>(x => progress.Report(new BatchProgress((int)(x.Share * 100), 100, x.Step)));
            await installer.InstallAsync(ffmpeg, ytDlp, p, ct);
            return new BatchResult(1, 0, false);
        }, _ =>
        {
            Log.Write($"{names} eingerichtet.");
            UseDownloadedTools();
        });
    }

    /// <summary>Uleimon logo under the cam on or off (sidebar switch). Off when Aitum Vertical already puts it in.</summary>
    public bool MusicOn
    {
        get => Engine.Settings.Audio.MusicEnabled;
        set
        {
            if (value == Engine.Settings.Audio.MusicEnabled)
            {
                return;
            }

            Engine.Settings.Audio.MusicEnabled = value;
            OnPropertyChanged();
            Log.Write(value ? $"Hintergrundmusik: an (Lieder aus {Engine.Settings.Audio.ResolvedMusicFolder})" : "Hintergrundmusik: aus");
            try
            {
                var s = SettingsStore.Load(SettingsPath);
                s.Audio.MusicEnabled = value;
                SettingsStore.Save(s, SettingsPath);
                Settings.ReloadCommand.Execute(null);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                Log.Write($"Einstellung konnte nicht gespeichert werden: {ex.Message}");
            }
        }
    }

    public bool LogoOn
    {
        get => Engine.Settings.Logo.Enabled;
        set
        {
            if (value == Engine.Settings.Logo.Enabled)
            {
                return;
            }

            Engine.Settings.Logo.Enabled = value;
            OnPropertyChanged();
            Log.Write(value ? "Uleimon-Logo: an (UClip setzt es unter die Cam)" : "Uleimon-Logo: aus (kommt schon aus Aitum Vertical)");
            try
            {
                var s = SettingsStore.Load(SettingsPath);
                s.Logo.Enabled = value;
                SettingsStore.Save(s, SettingsPath);
                Settings.ReloadCommand.Execute(null);
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
            }
        }
    }

    /// <summary>Saves the Zeitraffer-Highlight choices without touching the other settings.</summary>
    public void SaveStoryReel(Action<UCut.Settings.StoryReelSettings> change)
    {
        change(Engine.Settings.StoryReel);
        try
        {
            var s = SettingsStore.Load(SettingsPath);
            change(s.StoryReel);
            SettingsStore.Save(s, SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
        }
    }

    public void SaveHighlight(Action<UCut.Settings.HighlightSettings> change)
    {
        change(Engine.Settings.Highlight);
        try
        {
            var s = SettingsStore.Load(SettingsPath);
            change(s.Highlight);
            SettingsStore.Save(s, SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
        }
    }

    /// <summary>Saves the "show the upload steps" switch without touching the other settings.</summary>
    public void SetShowUploadHint(bool show)
    {
        Engine.Settings.Upload.ShowUploadHint = show;
        try
        {
            var s = SettingsStore.Load(SettingsPath);
            s.Upload.ShowUploadHint = show;
            SettingsStore.Save(s, SettingsPath);
            Settings.ReloadCommand.Execute(null);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
        }
    }

    private void SaveVolume()
    {
        try
        {
            var s = SettingsStore.Load(SettingsPath);
            s.Volume = Sound.Current.Volume;
            SettingsStore.Save(s, SettingsPath);
            Engine.Settings.Volume = s.Volume;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Write($"Lautstärke nicht gespeichert: {ex.Message}");
        }
    }

    /// <summary>Saves whether "Auto" is on (so it comes back after a restart) and from when missed Aitum clips are caught up.</summary>
    private void RememberAutoWatch(bool on)
    {
        try
        {
            var s = SettingsStore.Load(SettingsPath);
            s.AutoWatch = on;
            if (on && s.WatchSince is null)
            {
                // First time: today's clips still count, older ones are left alone.
                s.WatchSince = DateTimeOffset.Now.Date;
            }

            SettingsStore.Save(s, SettingsPath);
            Engine.Settings.AutoWatch = s.AutoWatch;
            Engine.Settings.WatchSince = s.WatchSince;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log.Write($"Einstellung nicht gespeichert: {ex.Message}");
        }
    }

    /// <summary>When programs were downloaded earlier but the settings still point elsewhere: use the downloaded ones.</summary>
    private bool UseDownloadedTools()
    {
        var found = new ToolInstaller(new System.Net.Http.HttpClient(), ToolInstaller.DefaultFolder).Existing();
        var s = SettingsStore.Load(SettingsPath);
        var changed = false;
        if (found.Ffmpeg is not null && found.Ffprobe is not null && !string.Equals(s.FfmpegPath, found.Ffmpeg, StringComparison.OrdinalIgnoreCase))
        {
            (s.FfmpegPath, s.FfprobePath) = (found.Ffmpeg, found.Ffprobe);
            changed = true;
        }

        if (found.YtDlp is not null && !string.Equals(s.TwitchClips.YtDlpPath, found.YtDlp, StringComparison.OrdinalIgnoreCase))
        {
            s.TwitchClips.YtDlpPath = found.YtDlp;
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        SettingsStore.Save(s, SettingsPath);
        ReloadEngine();
        Settings.ReloadCommand.Execute(null);
        return true;
    }

    /// <summary>Runs one long job at a time on a background thread, with progress, cancel and keep-awake.</summary>
    public async Task RunJobAsync(string title, Func<IProgress<BatchProgress>, CancellationToken, Task<BatchResult>> job, Action<BatchResult>? done = null)
    {
        if (JobRunning)
        {
            Dialogs.Info("UClip", "Es läuft schon eine Aufgabe. Warte, bis sie fertig ist, oder brich sie unten ab.");
            return;
        }

        _jobCts = new CancellationTokenSource();
        JobRunning = true;
        JobTitle = title;
        JobDetail = "";
        JobProgress = 0;
        Shell.KeepAwake(true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = new BatchProgress(0, 0, "");
        void Tick() => JobTime = UCut.App.JobClock.Text(clock.Elapsed, last.Done, last.Total);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
        var progress = new Progress<BatchProgress>(p =>
        {
            last = p;
            Tick();
            JobProgress = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            JobDetail = p.Total == 0 ? "" : $"{Math.Min(p.Done + 1, p.Total)} von {p.Total}: {p.Current}";
        });
        try
        {
            var ct = _jobCts.Token;
            var result = await Task.Run(() => job(progress, ct), CancellationToken.None);
            done?.Invoke(result);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            Log.Write($"Fehler: {ex.Message}");
            if (ex is not OperationCanceledException)
            {
                Dialogs.Info("UClip – Fehler", ex.Message);
            }
        }
        finally
        {
            timer.Stop();
            Log.Write($"{title}: fertig nach {UCut.App.JobClock.Clock(clock.Elapsed)}");
            JobTime = "";
            Shell.KeepAwake(false);
            JobRunning = false;
            JobDetail = "";
            _jobCts.Dispose();
            _jobCts = null;
            Library.Refresh();
        }
    }

    /// <summary>Files dropped on the window or passed on the command line.</summary>
    public void AddFiles(IEnumerable<string> paths)
    {
        Import.Add(paths);
        Page = "import";
    }

    private void StartWatching()
    {
        if (!Directory.Exists(Engine.Settings.WatchFolder))
        {
            Dialogs.Info("Aitum-Ordner", $"Der Aitum-Ordner existiert nicht:\n{Engine.Settings.WatchFolder}\n\nStell ihn in den Einstellungen ein.");
            OnPropertyChanged(nameof(IsWatching));
            return;
        }

        _watchCts = new CancellationTokenSource();
        var ct = _watchCts.Token;
        var engine = Engine;
        _isWatching = true;
        OnPropertyChanged(nameof(IsWatching));
        _ = Task.Run(async () =>
        {
            try
            {
                await engine.WatchAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException)
            {
                Log.Write($"Überwachung gestoppt: {ex.Message}");
            }
            finally
            {
                _ = _ui.BeginInvoke(() =>
                {
                    _isWatching = false;
                    OnPropertyChanged(nameof(IsWatching));
                });
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        _watchCts?.Cancel();
        _jobCts?.Cancel();
        Shell.KeepAwake(false);
        Tablet.StopAsync().GetAwaiter().GetResult();
        Engine.Dispose();
    }
}

internal sealed class LogViewModel(MainViewModel main) : ObservableObject
{
    private const int MaxLines = 3000;

    public ObservableCollection<string> Lines { get; } = new(RunLog.Tail(Path.Combine(main.Engine.Settings.OutputFolder, UCutEngine.LogFileName), 300));

    public string? LastLine => Lines.Count > 0 ? Lines[^1] : null;

    public RelayCommand OpenFileCommand { get; } = new(_ =>
    {
        if (main.Log.FilePath is { } f && File.Exists(f))
        {
            Shell.Open(f);
        }
    });

    public RelayCommand OpenFolderCommand { get; } = new(_ => Shell.Open(main.Engine.Settings.OutputFolder));

    public void Add(string line)
    {
        Lines.Add(line);
        while (Lines.Count > MaxLines)
        {
            Lines.RemoveAt(0);
        }

        OnPropertyChanged(nameof(LastLine));
    }
}
