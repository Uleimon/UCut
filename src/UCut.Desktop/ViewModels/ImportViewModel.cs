using System.Collections.ObjectModel;
using System.IO;
using UCut.Pipeline;
using UCut.App;

namespace UCut.Desktop.ViewModels;

internal sealed class QueueItem(string path) : ObservableObject
{
    private string _status = "wartet";

    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string Status { get => _status; set => Set(ref _status, value); }
}

/// <summary>Own clips: drop or pick videos, choose the game, let UCut cut, caption and finish them.</summary>
internal sealed class ImportViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private string _game = "";

    public ImportViewModel(MainViewModel main)
    {
        _main = main;
        AddFilesCommand = new RelayCommand(_ => Add(_main.Dialogs.PickFiles("Clips hinzufügen", WpfDialogs.VideoFilter, true)));
        AddFolderCommand = new RelayCommand(_ =>
        {
            if (_main.Dialogs.PickFolder("Ordner mit Clips wählen") is { } f)
            {
                Add([f]);
            }
        });
        RemoveCommand = new RelayCommand(p => { if (p is QueueItem q) { Items.Remove(q); Changed(); } }, _ => !_main.JobRunning);
        ClearCommand = new RelayCommand(_ => { Items.Clear(); Changed(); }, _ => !_main.JobRunning && Items.Count > 0);
        StartCommand = new AsyncCommand(StartAsync, () => Items.Any(i => i.Status != "fertig") && !_main.JobRunning);
        PickLongVideoCommand = new RelayCommand(_ =>
        {
            if (_main.Dialogs.PickFiles("Langes Video wählen", WpfDialogs.VideoFilter, false) is [var file])
            {
                LongVideo = file;
            }
        });
        RawFolderCommand = new AsyncCommand(() => RunRawFolderAsync(true), () => !_main.JobRunning);
        PickStoryFolderCommand = new RelayCommand(_ =>
        {
            if (_main.Dialogs.PickFolder("Story-Reel-Ordner wählen (z. B. G:\\Clips, darin liegt „Rohvideo“)") is not { } f)
            {
                return;
            }

            // picked the Rohvideo folder itself: its parent is the main folder
            if (string.Equals(System.IO.Path.GetFileName(f.TrimEnd('\\', '/')), "Rohvideo", StringComparison.OrdinalIgnoreCase))
            {
                f = System.IO.Path.GetDirectoryName(f.TrimEnd('\\', '/')) ?? f;
            }

            _main.SaveStoryReel(s => { s.Folder = f; s.RawFolder = ""; });
            OnPropertyChanged(nameof(RawFolder));
            OnPropertyChanged(nameof(StoryFolder));
        });
        OpenRawFolderCommand = new RelayCommand(_ =>
        {
            System.IO.Directory.CreateDirectory(RawFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RawFolder) { UseShellExecute = true });
        });
        if (System.Windows.Application.Current is not null)
        {
            StartRawTimer();
        }

        FindMomentsCommand = new AsyncCommand(FindMomentsAsync, () => System.IO.File.Exists(LongVideo.Trim().Trim('"')) && !_main.JobRunning);
    }

    public ObservableCollection<QueueItem> Items { get; } = [];
    public ObservableCollection<string> KnownGames { get; } = [];

    public AsyncCommand RawFolderCommand { get; }
    public RelayCommand OpenRawFolderCommand { get; }
    public RelayCommand PickStoryFolderCommand { get; }
    public RelayCommand AddFilesCommand { get; }
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand RemoveCommand { get; }
    public RelayCommand ClearCommand { get; }
    public AsyncCommand StartCommand { get; }
    public RelayCommand PickLongVideoCommand { get; }
    public AsyncCommand FindMomentsCommand { get; }

    private string _longVideo = "";
    private string _wish = "";
    private int _maxMoments = 5;

    public string LongVideo { get => _longVideo; set => Set(ref _longVideo, value ?? ""); }
    public string Wish { get => _wish; set => Set(ref _wish, value ?? ""); }
    public int MaxMoments { get => _maxMoments; set => Set(ref _maxMoments, Math.Clamp(value, 1, 30)); }

    private Task FindMomentsAsync()
    {
        var video = LongVideo.Trim().Trim('"');
        var wish = string.IsNullOrWhiteSpace(Wish) ? null : Wish.Trim();
        var game = string.IsNullOrWhiteSpace(Game) ? null : Game.Trim();
        var max = MaxMoments;
        var engine = _main.Engine;
        return _main.RunJobAsync($"Momente in {System.IO.Path.GetFileName(video)} finden", (progress, ct) =>
            engine.ClipsFromLongVideoAsync(video, wish, max, game, progress, ct), r =>
        {
            if (r.Failed > 0)
            {
                _main.Dialogs.Info("UClip", $"{r.Done} Clip(s) fertig, {r.Failed} mit Fehler. Details stehen im Protokoll.");
            }
            else if (r.Done > 0 && !r.Cancelled)
            {
                _main.Page = "library";
            }
            else if (r.Done == 0 && !r.Cancelled)
            {
                _main.Dialogs.Info("UClip", "Keine passenden Momente gefunden. Details stehen im Protokoll.");
            }
        });
    }

    /// <summary>"clips" = normal clips, "highlight" = one Zeitraffer-Highlight video per video, "keep" = unverändert lassen, "story" = Story-Reel.</summary>
    public string Mode
    {
        get => _main.Engine.Settings.Highlight.Mode is "highlight" or "keep" or "story" ? _main.Engine.Settings.Highlight.Mode : "clips";
        set
        {
            if (value is not ("clips" or "highlight" or "keep" or "story") || value == Mode)
            {
                return;
            }

            _main.SaveHighlight(h => h.Mode = value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHighlight));
            OnPropertyChanged(nameof(IsStory));
        }
    }

    public bool IsHighlight => Mode == "highlight";

    public bool IsStory => Mode == "story";

    /// <summary>Where the raw videos for story reels are (G:\Clips\Rohvideo by default).</summary>
    public string RawFolder => _main.Engine.StoryRawFolder;

    public string StoryFolder => _main.Engine.StoryFolder;

    public bool StoryAutoCheck
    {
        get => _main.Engine.Settings.StoryReel.AutoCheck;
        set
        {
            _main.SaveStoryReel(s => s.AutoCheck = value);
            OnPropertyChanged();
        }
    }

    private System.Windows.Threading.DispatcherTimer? _rawTimer;

    /// <summary>Every 10 minutes: new raw videos are turned into story reels when UClip has nothing else to do.</summary>
    private void StartRawTimer()
    {
        _rawTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMinutes(10), System.Windows.Threading.DispatcherPriority.Background, async (_, _) =>
        {
            if (!StoryAutoCheck || _main.JobRunning)
            {
                return;
            }

            var pending = await Task.Run(() => _main.Engine.PendingRawVideos().Count).ConfigureAwait(true);
            if (pending > 0 && !_main.JobRunning)
            {
                await RunRawFolderAsync(false).ConfigureAwait(true);
            }
        }, System.Windows.Application.Current.Dispatcher);
    }

    private bool AskForce(BatchResult r) =>
        r.Blocked is { } why && _main.Dialogs.Confirm("Story-Reel",
            $"Es läuft schon ein Story-Reel-Durchgang, oder eine alte Sperre ist liegen geblieben.\n\n{why}\n\n" +
            "Läuft gerade wirklich nichts anderes in G:\\Clips (z. B. deine eigene Auto-Schnitt-Automatik)? Dann „Ja“: UClip löscht die Sperre und startet.");

    private async Task RunRawFolderAsync(bool fromButton, bool force = false)
    {
        var engine = _main.Engine;
        var again = false;
        await _main.RunJobAsync("Story-Reels aus dem Rohvideo-Ordner", (progress, ct) => engine.ProcessRawFolderAsync(progress, force, ct), r =>
        {
            if (!fromButton)
            {
                return;
            }

            if (r.Blocked is not null)
            {
                again = AskForce(r);
                return;
            }

            if (r.Failed > 0)
            {
                _main.Dialogs.Info("UClip", $"{r.Done} Rohvideo(s) fertig, {r.Failed} mit Fehler. Details stehen im Protokoll.");
            }
            else if (r.Done == 0 && !r.Cancelled)
            {
                _main.Dialogs.Info("UClip", $"Keine neuen Rohvideos in {RawFolder}.\n\nVideos, die in den letzten 5 Minuten geändert wurden, warten noch. " +
                    "Schon verarbeitete Videos stehen in _Werkzeug\\verarbeitet.json und werden übersprungen.\n\n" +
                    "Ein Video nochmal machen: oben „Videos wählen …“, das Video auswählen und „Fertig machen“ klicken.");
            }
            else if (r.Done > 0)
            {
                _main.Page = "library";
            }
        }).ConfigureAwait(true);
        if (again)
        {
            await RunRawFolderAsync(true, true).ConfigureAwait(true);
        }
    }

    private async Task StartStoryAsync(bool force = false)
    {
        var again = false;
        var todo = Items.Where(i => i.Status != "fertig").ToList();
        foreach (var i in todo)
        {
            i.Status = "wartet";
        }

        var engine = _main.Engine;
        await _main.RunJobAsync($"Story-Reels aus {todo.Count} Video(s)", (progress, ct) => engine.StoryReelsAsync(todo.Select(t => t.Path).ToList(), progress, force, ct), r =>
        {
            if (r.Blocked is not null)
            {
                foreach (var i in todo)
                {
                    i.Status = "wartet";
                }

                again = AskForce(r);
                return;
            }

            foreach (var i in todo)
            {
                i.Status = r.Cancelled ? "abgebrochen" : "fertig (siehe Protokoll)";
            }

            if (r.Failed > 0)
            {
                _main.Dialogs.Info("UClip", $"{r.Done} Video(s) fertig, {r.Failed} mit Fehler. Details stehen im Protokoll.");
            }
            else if (r.Done > 0 && !r.Cancelled)
            {
                _main.Page = "library";
            }
        }).ConfigureAwait(true);
        if (again)
        {
            await StartStoryAsync(true).ConfigureAwait(true);
        }
    }

    public bool AskOnImport
    {
        get => _main.Engine.Settings.Highlight.AskOnImport;
        set
        {
            _main.SaveHighlight(h => h.AskOnImport = value);
            OnPropertyChanged();
        }
    }

    private static readonly int[] Lengths = [30, 45, 60, 90, 120, 180];

    /// <summary>Instance property so the XAML binding finds it.</summary>
#pragma warning disable CA1822
    public IReadOnlyList<int> LengthChoices => Lengths;
#pragma warning restore CA1822

    public int HighlightSeconds
    {
        get => _main.Engine.Settings.Highlight.Seconds;
        set
        {
            _main.SaveHighlight(h => h.Seconds = Math.Clamp(value, 15, 600));
            OnPropertyChanged();
        }
    }

    private string _highlightWish = "";

    /// <summary>Optional: what should be in the highlight video (needs the Claude key).</summary>
    public string HighlightWish { get => _highlightWish; set => Set(ref _highlightWish, value ?? ""); }

    /// <summary>Empty = automatic (fresh clips: running game, older ones: Unsortiert).</summary>
    public string Game { get => _game; set => Set(ref _game, value ?? ""); }

    public bool IsEmpty => Items.Count == 0;

    public void Add(IEnumerable<string> paths)
    {
        var files = ClipImport.Collect(paths, out _);
        if (files.Count > 0 && AskOnImport && !_main.JobRunning)
        {
            Mode = _main.Dialogs.Choose("Was soll daraus werden?",
                "Wie soll UClip mit den Videos umgehen? (Die Frage kannst du unter „Clips hinzufügen“ abschalten.)",
                [
                    ("clips", "✂ Clips machen", "Wie bisher: Schnitt, Hochformat, Untertitel, Logo, Hook, Musik."),
                    ("highlight", "⏩ Zeitraffer-Highlight", "EIN kurzes Video pro Aufnahme: Spiel im Zeitraffer, Reden normal mit Untertiteln, nur die besten Szenen."),
                    ("story", "🎬 Story-Reel", "Nach deiner Auto-Schnitt-Anleitung: Claude sucht die Story, jede Pause raus, Punch-ins, Hook, Pointe, Endkarte. Landet in „Fertig“ mit Storyboard."),
                    ("keep", "🔒 Unverändert lassen", "Das Video bleibt genau so, wie es ist. Es bekommt nur Titel, Hashtags und kommt in die Bibliothek."),
                ], Mode) ?? Mode;
        }

        foreach (var f in files)
        {
            if (!Items.Any(i => string.Equals(i.Path, f, StringComparison.OrdinalIgnoreCase)))
            {
                Items.Add(new QueueItem(f));
            }
        }

        KnownGames.Clear();
        foreach (var g in _main.Library.Games.Where(g => g != LibraryViewModel.AllGames))
        {
            KnownGames.Add(g);
        }

        Changed();
    }

    private void Changed() => OnPropertyChanged(nameof(IsEmpty));

    private async Task StartAsync()
    {
        if (IsHighlight)
        {
            await StartHighlightsAsync().ConfigureAwait(true);
            return;
        }

        if (IsStory)
        {
            await StartStoryAsync().ConfigureAwait(true);
            return;
        }

        var todo = Items.Where(i => i.Status != "fertig").ToList();
        var keep = Mode == "keep";
        foreach (var i in todo)
        {
            i.Status = "wartet";
        }

        var game = string.IsNullOrWhiteSpace(Game) ? null : Game.Trim();
        var engine = _main.Engine;
        void Finished(ClipResult r) => System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            foreach (var i in todo.Where(i => string.Equals(i.Path, r.Metadata.SourceFile, StringComparison.OrdinalIgnoreCase)))
            {
                i.Status = "fertig";
            }
        });

        engine.ClipFinished += Finished;
        try
        {
            await _main.RunJobAsync($"{todo.Count} Clip(s) werden bearbeitet", (progress, ct) =>
            {
                var both = new Progress<BatchProgress>(p =>
                {
                    progress.Report(p);
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        foreach (var stale in todo.Where(i => i.Status == "läuft"))
                        {
                            stale.Status = "Fehler (siehe Protokoll)";
                        }

                        if (todo.FirstOrDefault(i => i.Name == p.Current && i.Status == "wartet") is { } current)
                        {
                            current.Status = "läuft";
                        }
                    });
                });
                return engine.ProcessFilesAsync(todo.Select(t => t.Path), game, keep, both, ct);
            }, r =>
            {
                foreach (var i in todo.Where(i => i.Status == "läuft"))
                {
                    i.Status = r.Cancelled ? "abgebrochen" : "Fehler (siehe Protokoll)";
                }

                if (r.Failed > 0)
                {
                    _main.Dialogs.Info("UClip", $"{r.Done} Clip(s) fertig, {r.Failed} mit Fehler. Details stehen im Protokoll.");
                }
                else if (r.Done > 0 && !r.Cancelled)
                {
                    _main.Page = "library";
                }
            });
        }
        finally
        {
            engine.ClipFinished -= Finished;
        }
    }

    private async Task StartHighlightsAsync()
    {
        var todo = Items.Where(i => i.Status != "fertig").ToList();
        var game = string.IsNullOrWhiteSpace(Game) ? null : Game.Trim();
        var wish = string.IsNullOrWhiteSpace(HighlightWish) ? null : HighlightWish.Trim();
        var seconds = HighlightSeconds;
        var engine = _main.Engine;
        var done = 0;
        var failed = 0;
        foreach (var item in todo)
        {
            item.Status = "läuft";
            var ok = false;
            var cancelled = false;
            await _main.RunJobAsync($"Zeitraffer-Highlight aus {item.Name}", (progress, ct) =>
                engine.HighlightFromVideoAsync(item.Path, seconds, wish, game, progress, ct), r =>
            {
                ok = r.Done > 0;
                cancelled = r.Cancelled;
            }).ConfigureAwait(true);
            item.Status = ok ? "fertig" : cancelled ? "abgebrochen" : "nichts gefunden / Fehler (siehe Protokoll)";
            if (ok)
            {
                done++;
            }
            else
            {
                failed++;
            }

            if (cancelled)
            {
                break;
            }
        }

        if (failed > 0)
        {
            _main.Dialogs.Info("UClip", $"{done} Highlight-Video(s) fertig, {failed} ohne Ergebnis. Details stehen im Protokoll.");
        }
        else if (done > 0)
        {
            _main.Page = "library";
        }
    }
}
