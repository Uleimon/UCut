using System.IO;
using UCut.App;
using UCut.Editing;
using UCut.Settings;
using UCut.Upload;

namespace UCut.Desktop.ViewModels;

/// <summary>The important settings as a form. Everything else stays in settings.json (button "Datei öffnen").</summary>
internal sealed class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private UCutSettings _s = new();
    private string _claudeKey = "";
    private string _toolStatus = "";
    private bool _ffmpegOk;
    private bool _ytDlpOk;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        Load();
        SaveCommand = new RelayCommand(_ => Save());
        NewTabletCodeCommand = new RelayCommand(_ =>
        {
            _s.Tablet.Code = UCut.Tablet.TabletServer.NewCode();
            if (Save())
            {
                _main.Dialogs.Info("Tablet-App", $"Neuer Code: {_s.Tablet.Code}\n\nDas Tablet muss den neuen Code einmal eingeben. Mit dem alten Code kommt niemand mehr rein.");
            }
        });
        _main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TabletStatus))
            {
                OnPropertyChanged(nameof(TabletStatus));
            }
        };
        ConnectCommand = new AsyncCommand(async p =>
        {
            if (p is not string name || !Enum.TryParse<UploadPlatform>(name, out var platform) || !Save())
            {
                return;
            }

            var account = await _main.Engine.Uploads.ConnectAsync(platform, new AuthUi(_main.Dialogs));
            RefreshAccounts();
            _main.Dialogs.Info("Konto verbunden", $"{account.Label} ist verbunden.");
        });
        RemoveAccountCommand = new RelayCommand(p =>
        {
            if (p is AccountItem a && _main.Dialogs.Confirm("Konto entfernen", $"{a.Label} aus UClip entfernen? Du kannst es jederzeit neu verbinden."))
            {
                _main.Engine.Uploads.Accounts.Remove(a.Id);
                RefreshAccounts();
            }
        });
        DevConsoleCommand = new RelayCommand(p => Shell.Open(p switch
        {
            "YouTube" => "https://console.cloud.google.com/apis/credentials",
            "TikTok" => "https://developers.tiktok.com/apps/",
            _ => "https://developers.facebook.com/apps/",
        }));
        ReloadCommand = new RelayCommand(_ => Load());
        OpenMusicFolderCommand = new RelayCommand(_ =>
        {
            Directory.CreateDirectory(_s.Audio.ResolvedMusicFolder);
            Shell.Open(_s.Audio.ResolvedMusicFolder);
        });
        OpenFileCommand = new RelayCommand(_ => Shell.Open(_main.SettingsPath));
        BrowseCommand = new RelayCommand(p =>
        {
            if (_main.Dialogs.PickFolder("Ordner wählen") is { } f)
            {
                if (p is "watch")
                {
                    WatchFolder = f;
                }
                else if (p is "music")
                {
                    MusicFolder = f;
                }
                else
                {
                    OutputFolder = f;
                }
            }
        });
        InstallCommand = new RelayCommand(p => _ = _main.InstallToolsAsync(p is "ffmpeg", p is "ytdlp"));
        PickPartCommand = new RelayCommand(p =>
        {
            if (_main.Dialogs.PickFiles(p is "intro" ? "Intro wählen" : "Outro wählen",
                    "Video oder Bild|*.mp4;*.mov;*.mkv;*.webm;*.png;*.jpg;*.jpeg|Alle Dateien|*.*", false) is [var file])
            {
                if (p is "intro")
                {
                    IntroPath = file;
                }
                else
                {
                    OutroPath = file;
                }
            }
        });
        ClearPartCommand = new RelayCommand(p =>
        {
            if (p is "intro")
            {
                IntroPath = "";
            }
            else
            {
                OutroPath = "";
            }
        });
        TwitchConsoleCommand = new RelayCommand(_ => Shell.Open("https://dev.twitch.tv/console/apps"));
        AnthropicConsoleCommand = new RelayCommand(_ => Shell.Open("https://console.anthropic.com/settings/keys"));
    }

    public RelayCommand SaveCommand { get; }
    public RelayCommand NewTabletCodeCommand { get; }
    public AsyncCommand ConnectCommand { get; }
    public RelayCommand RemoveAccountCommand { get; }
    public RelayCommand DevConsoleCommand { get; }
    public System.Collections.ObjectModel.ObservableCollection<AccountItem> Accounts { get; } = [];

    public string YouTubeClientId { get => _s.Upload.YouTubeClientId; set { _s.Upload.YouTubeClientId = value.Trim(); OnPropertyChanged(); } }
    public string YouTubeClientSecret { get => _s.Upload.YouTubeClientSecret; set { _s.Upload.YouTubeClientSecret = value.Trim(); OnPropertyChanged(); } }
    public string TikTokClientKey { get => _s.Upload.TikTokClientKey; set { _s.Upload.TikTokClientKey = value.Trim(); OnPropertyChanged(); } }
    public string TikTokClientSecret { get => _s.Upload.TikTokClientSecret; set { _s.Upload.TikTokClientSecret = value.Trim(); OnPropertyChanged(); } }
    public string InstagramAppId { get => _s.Upload.InstagramAppId; set { _s.Upload.InstagramAppId = value.Trim(); OnPropertyChanged(); } }
    public string InstagramAppSecret { get => _s.Upload.InstagramAppSecret; set { _s.Upload.InstagramAppSecret = value.Trim(); OnPropertyChanged(); } }
    public string CallbackAddress => $"http://127.0.0.1:{_s.Upload.CallbackPort}/callback/";

    public IReadOnlyList<Choice<string>> YouTubePrivacies { get; } =
        [new("private", "Privat (bis Google die App geprüft hat, geht nur das)"), new("unlisted", "Nicht gelistet"), new("public", "Öffentlich")];

    public Choice<string> YouTubePrivacy
    {
        get => YouTubePrivacies.FirstOrDefault(c => c.Value == _s.Upload.YouTubePrivacy) ?? YouTubePrivacies[0];
        set { _s.Upload.YouTubePrivacy = value.Value; OnPropertyChanged(); }
    }

    public IReadOnlyList<Choice<string>> TikTokModes { get; } =
        [new("inbox", "Als Entwurf in die TikTok-App (dort posten)"), new("direct", "Direkt posten (privat, bis TikTok die App geprüft hat)")];

    public Choice<string> TikTokMode
    {
        get => TikTokModes.FirstOrDefault(c => c.Value == _s.Upload.TikTokMode) ?? TikTokModes[0];
        set { _s.Upload.TikTokMode = value.Value; OnPropertyChanged(); }
    }

    public void RefreshAccounts()
    {
        Accounts.Clear();
        foreach (var a in _main.Engine.Uploads.Accounts.Accounts.OrderBy(a => a.Platform).ThenBy(a => a.Name))
        {
            Accounts.Add(new AccountItem(a));
        }
    }

    public RelayCommand ReloadCommand { get; }
    public RelayCommand OpenMusicFolderCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand BrowseCommand { get; }
    public RelayCommand InstallCommand { get; }
    public RelayCommand PickPartCommand { get; }
    public RelayCommand ClearPartCommand { get; }
    public RelayCommand TwitchConsoleCommand { get; }
    public RelayCommand AnthropicConsoleCommand { get; }

    public string SettingsPath => _main.SettingsPath;

    public string WatchFolder { get => _s.WatchFolder; set { _s.WatchFolder = value; OnPropertyChanged(); } }
    public bool UseClaudeCode { get => _s.Writer.UseClaudeCode; set { _s.Writer.UseClaudeCode = value; OnPropertyChanged(); } }
    public bool RecycleRemuxedMkv { get => _s.RecycleRemuxedMkv; set { _s.RecycleRemuxedMkv = value; OnPropertyChanged(); } }
    public string OutputFolder { get => _s.OutputFolder; set { _s.OutputFolder = value; OnPropertyChanged(); } }
    public string FfmpegPath { get => _s.FfmpegPath; set { _s.FfmpegPath = value; _s.FfprobePath = DeriveProbe(value); OnPropertyChanged(); } }
    public string YtDlpPath { get => _s.TwitchClips.YtDlpPath; set { _s.TwitchClips.YtDlpPath = value; OnPropertyChanged(); } }

    public string TwitchChannel { get => _s.Games.TwitchChannel; set { _s.Games.TwitchChannel = value.Trim(); OnPropertyChanged(); } }
    public string TwitchClientId { get => _s.Games.TwitchClientId; set { _s.Games.TwitchClientId = value.Trim(); OnPropertyChanged(); } }
    public string TwitchClientSecret { get => _s.Games.TwitchClientSecret; set { _s.Games.TwitchClientSecret = value.Trim(); OnPropertyChanged(); } }
    public string ClaudeKey { get => _claudeKey; set => Set(ref _claudeKey, value.Trim()); }
    public bool UseClaude { get => _s.Writer.UseClaude; set { _s.Writer.UseClaude = value; OnPropertyChanged(); } }
    public bool TrendHashtags { get => _s.Writer.TrendHashtags; set { _s.Writer.TrendHashtags = value; OnPropertyChanged(); } }
    public bool TabletEnabled
    {
        get => _s.Tablet.Enabled;
        set
        {
            _s.Tablet.Enabled = value;
            OnPropertyChanged();
            _main.SetTabletEnabled(value);
        }
    }
    public int TabletPort { get => _s.Tablet.Port; set { _s.Tablet.Port = Math.Clamp(value, 1024, 65535); OnPropertyChanged(); } }
    public string TabletStatus => _main.TabletStatus;
    public bool ShowUploadHint { get => _s.Upload.ShowUploadHint; set { _s.Upload.ShowUploadHint = value; OnPropertyChanged(); } }
    public bool YouTubeThumbnail { get => _s.Writer.YouTubeThumbnail; set { _s.Writer.YouTubeThumbnail = value; OnPropertyChanged(); } }
    public string ChannelName { get => _s.Writer.ChannelName; set { _s.Writer.ChannelName = value; OnPropertyChanged(); } }
    public string CommonHashtags { get => string.Join(" ", _s.Games.CommonHashtags); set { _s.Games.CommonHashtags = value.Split(' ', StringSplitOptions.RemoveEmptyEntries); OnPropertyChanged(); } }

    public IReadOnlyList<Choice<string>> WhisperModels { get; } =
        [new("small", "Schnell (small)"), new("medium", "Genau (medium, Standard)"), new("largeV3Turbo", "Sehr genau (large turbo, braucht mehr Leistung)")];

    public Choice<string> WhisperModel
    {
        get => WhisperModels.FirstOrDefault(m => string.Equals(m.Value, _s.Whisper.Model, StringComparison.OrdinalIgnoreCase)) ?? WhisperModels[1];
        set { _s.Whisper.Model = value.Value; OnPropertyChanged(); }
    }

    public string Language { get => _s.Whisper.Language; set { _s.Whisper.Language = value.Trim(); OnPropertyChanged(); } }
    public bool InstantWatch { get => _s.Whisper.InstantWatch; set { _s.Whisper.InstantWatch = value; OnPropertyChanged(); } }
    public bool InstantImport { get => _s.Whisper.InstantImport; set { _s.Whisper.InstantImport = value; OnPropertyChanged(); } }

    public IReadOnlyList<Choice<ReframeMode>> ReframeModes { get; } =
        [new(UCut.Editing.ReframeMode.Split, "Cam oben, Spiel unten (Cam wird gesucht)"), new(UCut.Editing.ReframeMode.Crop, "Zuschneiden (Mitte)"), new(UCut.Editing.ReframeMode.Blur, "Ganzes Bild, unscharfer Hintergrund")];

    public Choice<ReframeMode> ReframeMode
    {
        get => ReframeModes.First(m => m.Value == _s.Reframe.Mode);
        set { _s.Reframe.Mode = value.Value; OnPropertyChanged(); }
    }

    public bool CaptionsEnabled { get => _s.Captions.Enabled; set { _s.Captions.Enabled = value; OnPropertyChanged(); } }
    public bool HookEnabled { get => _s.Captions.HookEnabled; set { _s.Captions.HookEnabled = value; OnPropertyChanged(); } }
    /// <summary>Height of the captions in percent from the top (75 = lower third, still in the middle).</summary>
    public int CaptionPosition
    {
        get => (int)Math.Round(_s.Captions.VerticalPosition * 100);
        set { _s.Captions.VerticalPosition = Math.Clamp(value, 20, 85) / 100.0; OnPropertyChanged(); }
    }

    public int CaptionSize { get => _s.Captions.FontSize; set { _s.Captions.FontSize = Math.Clamp(value, 30, 160); OnPropertyChanged(); } }
    public int WordsPerLine { get => _s.Captions.WordsPerLine; set { _s.Captions.WordsPerLine = Math.Clamp(value, 1, 8); OnPropertyChanged(); } }
    public string HighlightColor { get => _s.Captions.HighlightColor; set { _s.Captions.HighlightColor = value.Trim(); OnPropertyChanged(); } }
    public bool Uppercase { get => _s.Captions.Uppercase; set { _s.Captions.Uppercase = value; OnPropertyChanged(); } }
    public bool LogoEnabled { get => _s.Logo.Enabled; set { _s.Logo.Enabled = value; OnPropertyChanged(); } }
    public double MaxDeadStart { get => _s.Cut.MaxDeadStartSeconds; set { _s.Cut.MaxDeadStartSeconds = Math.Max(0, value); OnPropertyChanged(); } }
    public double MaxLength { get => _s.Cut.MaxLengthSeconds; set { _s.Cut.MaxLengthSeconds = Math.Clamp(value, 5, 600); OnPropertyChanged(); } }
    public bool UseGpu { get => _s.Whisper.UseGpu; set { _s.Whisper.UseGpu = value; OnPropertyChanged(); } }
    public bool FullPowerWhenIdle { get => _s.Whisper.FullPowerWhenIdle; set { _s.Whisper.FullPowerWhenIdle = value; OnPropertyChanged(); } }
    public int IdleMinutes { get => _s.Whisper.IdleMinutes; set { _s.Whisper.IdleMinutes = Math.Clamp(value, 1, 120); OnPropertyChanged(); } }

    public bool MusicEnabled { get => _s.Audio.MusicEnabled; set { _s.Audio.MusicEnabled = value; OnPropertyChanged(); } }

    /// <summary>Empty shows the default folder.</summary>
    public string MusicFolder
    {
        get => _s.Audio.ResolvedMusicFolder;
        set { _s.Audio.MusicFolder = string.Equals(value, UCut.Settings.AudioSettings.DefaultMusicFolder, StringComparison.OrdinalIgnoreCase) ? "" : value; OnPropertyChanged(); }
    }

    private static readonly (string Name, double Db)[] Levels =
        [("sehr leise (24 dB unter der Stimme)", 24), ("leise, im Hintergrund (18 dB, empfohlen)", 18), ("deutlich hörbar (12 dB)", 12)];

    public IReadOnlyList<string> MusicLevels { get; } = Levels.Select(l => l.Name).ToList();

    public string MusicLevel
    {
        get => Levels.MinBy(l => Math.Abs(l.Db - _s.Audio.MusicBelowDb)).Name;
        set { _s.Audio.MusicBelowDb = Levels.FirstOrDefault(l => l.Name == value, Levels[1]).Db; OnPropertyChanged(); }
    }

    public bool Ducking { get => _s.Audio.Ducking; set { _s.Audio.Ducking = value; OnPropertyChanged(); } }
    public bool KeepSeparateTracks { get => _s.Audio.KeepSeparateTracks; set { _s.Audio.KeepSeparateTracks = value; OnPropertyChanged(); } }

    /// <summary>The caption looks as tiles with a sample line (the keyword in the highlight colour).</summary>
    public IReadOnlyList<StyleTile> CaptionStyleTiles { get; } = UCut.Captions.CaptionStyles.All.Select(StyleTile.From).ToList();

    public IReadOnlyList<StyleTile> HookStyleTiles { get; } = UCut.Captions.CaptionStyles.Hooks.Select(StyleTile.From).ToList();

    public string CaptionStyle { get => UCut.Captions.CaptionStyles.Find(_s.Captions.Style).Name; set { _s.Captions.Style = value; OnPropertyChanged(); } }
    public string HookStyle { get => UCut.Captions.CaptionStyles.FindHook(_s.Captions.HookStyle).Name; set { _s.Captions.HookStyle = value; OnPropertyChanged(); } }
    public bool TextPunch { get => _s.Captions.TextPunch; set { _s.Captions.TextPunch = value; OnPropertyChanged(); } }
    public bool LaughZoom { get => _s.Cut.LaughZoom; set { _s.Cut.LaughZoom = value; OnPropertyChanged(); } }

    public IReadOnlyList<string> LayoutNames { get; } = ClipLayouts.Names.Select(n => n.Name).ToList();

    public string Layout
    {
        get => ClipLayouts.NameOf(_s.Cut.Layout);
        set { _s.Cut.Layout = ClipLayouts.Names.FirstOrDefault(n => n.Name == value, ClipLayouts.Names[0]).Layout; OnPropertyChanged(); }
    }

    public string IntroPath { get => _s.Cut.IntroPath; set { _s.Cut.IntroPath = value.Trim().Trim('"'); OnPropertyChanged(); } }
    public string OutroPath { get => _s.Cut.OutroPath; set { _s.Cut.OutroPath = value.Trim().Trim('"'); OnPropertyChanged(); } }

    public bool ReactionZoom { get => _s.Cut.ReactionZoom; set { _s.Cut.ReactionZoom = value; OnPropertyChanged(); } }

    public bool KeepEndOfLongClips { get => _s.Cut.KeepEndOfLongClips; set { _s.Cut.KeepEndOfLongClips = value; OnPropertyChanged(); } }

    public string ToolStatus { get => _toolStatus; private set => Set(ref _toolStatus, value); }
    public bool FfmpegOk { get => _ffmpegOk; private set => Set(ref _ffmpegOk, value); }
    public bool YtDlpOk { get => _ytDlpOk; private set => Set(ref _ytDlpOk, value); }

    public void UpdateTools(ToolCheck t)
    {
        FfmpegOk = t.Ffmpeg;
        YtDlpOk = t.YtDlp;
        ToolStatus = $"ffmpeg: {(t.Ffmpeg ? "gefunden" : "fehlt")} · yt-dlp: {(t.YtDlp ? "gefunden" : "fehlt")} · Twitch: {(t.Twitch ? "eingerichtet" : "nicht eingerichtet")} · Claude: {(t.Claude ? "aktiv" : "aus (kein Schlüssel)")}";
    }

    private void Load()
    {
        _s = SettingsStore.Load(_main.SettingsPath);
        _claudeKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") ?? "";
        foreach (var p in GetType().GetProperties())
        {
            OnPropertyChanged(p.Name);
        }

        RefreshAccounts();
    }

    private bool Save()
    {
        if (string.IsNullOrWhiteSpace(_s.OutputFolder))
        {
            _main.Dialogs.Info("Einstellungen", "Bitte einen Ausgabeordner wählen.");
            return false;
        }

        try
        {
            // Values that are not set on this page but saved elsewhere in the meantime must survive.
            var current = SettingsStore.Load(_main.SettingsPath);
            _s.Volume = current.Volume;
            _s.AutoWatch = current.AutoWatch;
            _s.WatchSince = current.WatchSince;
            SettingsStore.Save(_s, _main.SettingsPath);
            var oldKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") ?? "";
            if (!string.Equals(oldKey, ClaudeKey, StringComparison.Ordinal))
            {
                // Saved for the Windows user, so UCut and the command line find it after a restart too.
                Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", ClaudeKey.Length == 0 ? null : ClaudeKey, EnvironmentVariableTarget.User);
                Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", ClaudeKey.Length == 0 ? null : ClaudeKey);
            }

            _main.ReloadEngine();
            _main.Twitch.Refresh();
            _main.Log.Write("Einstellungen gespeichert.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _main.Dialogs.Info("Einstellungen", $"Speichern fehlgeschlagen: {ex.Message}");
            return false;
        }
    }

    private static string DeriveProbe(string ffmpeg)
    {
        if (string.Equals(ffmpeg, "ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            return "ffprobe";
        }

        var dir = Path.GetDirectoryName(ffmpeg);
        return string.IsNullOrEmpty(dir) ? "ffprobe" : Path.Combine(dir, "ffprobe" + Path.GetExtension(ffmpeg));
    }
}

internal sealed class AccountItem(UploadAccount account)
{
    public string Id => account.Id;
    public string Label => account.Label;
    public string Platform => UploadAccount.PlatformName(account.Platform);
    public string Name => account.Name;
    public UploadAccount Account => account;
}

/// <summary>Sign-in helpers for the uploaders: browser and a paste box (Instagram).</summary>
internal sealed class AuthUi(IDialogs dialogs) : IAuthUi
{
    public void OpenBrowser(string url) => Shell.Open(url);

    public Task<string?> AskAsync(string title, string message) => Task.FromResult(dialogs.Ask(title, message));
}

/// <summary>A style tile in the settings: name, font, colours and a sample line split around the coloured word.</summary>
internal sealed record StyleTile(string Name, System.Windows.Media.FontFamily Font, System.Windows.Media.Brush Text, System.Windows.Media.Brush Highlight,
                                 System.Windows.Media.Brush Outline, System.Windows.Media.Brush? Box, System.Windows.Media.Brush? Marker, string Before, string Word, string After,
                                 System.Windows.FontStyle Italic)
{
    private static System.Windows.Media.SolidColorBrush B(string hex)
    {
        var brush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    public static StyleTile From(UCut.Captions.CaptionStyle s)
    {
        string U(string t) => s.Uppercase ? t.ToUpperInvariant() : t;
        var marker = s.Mode == UCut.Captions.CaptionMode.Marker;
        var plain = s.Mode == UCut.Captions.CaptionMode.Plain;
        return new StyleTile(s.Name, new System.Windows.Media.FontFamily(s.Font), B(s.Text), plain ? B(s.Text) : marker ? B(s.Text) : B(s.Highlight), B(s.Outline),
            null, marker ? B(s.Highlight) : null, U("Wer hat noch "), U("Kredit"), U("?"), System.Windows.FontStyles.Normal);
    }

    public static StyleTile From(UCut.Captions.HookStyle h)
    {
        var text = h.Name == "Automatisch" ? "passt sich der Stimmung an" : h.Uppercase ? "LACHFLASH IM STREAM" : "Lachflash im Stream";
        return new StyleTile(h.Name, new System.Windows.Media.FontFamily(h.Font), B(h.Text), B(h.Text), B(h.Outline), h.Box ? B(h.Outline) : null, null,
            text, "", "", h.Italic ? System.Windows.FontStyles.Italic : System.Windows.FontStyles.Normal);
    }
}
