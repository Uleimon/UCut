using System.Text.Json;
using System.Text.Json.Serialization;

namespace UCut.Settings;

/// <summary>All user settings of UCut. Stored as JSON (see <see cref="SettingsStore"/>).</summary>
public sealed class UCutSettings
{
    /// <summary>Folder where Aitum Vertical (or OBS) saves the vertical replays/clips.</summary>
    public string WatchFolder { get; set; } = "";

    /// <summary>OBS remux makes every clip twice: put the MKV into the recycle bin when the MP4 next to it is complete and the same.</summary>
    public bool RecycleRemuxedMkv { get; set; }

    /// <summary>Volume of every player in the window, 0 to 1.</summary>
    public double Volume { get; set; } = 0.3;

    /// <summary>"Auto" (watch the Aitum folder) was on when UCut was closed: switch it on again at start.</summary>
    public bool AutoWatch { get; set; }

    /// <summary>
    /// Aitum clips from this time on are made even if UCut was closed or "Auto" was off when they were recorded.
    /// Set the first time "Auto" is switched on, so years of old clips are not all made at once.
    /// </summary>
    public DateTimeOffset? WatchSince { get; set; }

    /// <summary>Root folder for finished clips. Every clip lands in a subfolder named after the game.</summary>
    public string OutputFolder { get; set; } = "";

    /// <summary>Path to ffmpeg. "ffmpeg" means: take it from PATH.</summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>Path to ffprobe. "ffprobe" means: take it from PATH.</summary>
    public string FfprobePath { get; set; } = "ffprobe";

    public WhisperSettings Whisper { get; set; } = new();
    public CaptionSettings Captions { get; set; } = new();
    public CutSettings Cut { get; set; } = new();
    public LogoSettings Logo { get; set; } = new();
    public ReframeSettings Reframe { get; set; } = new();
    public GameSettings Games { get; set; } = new();
    public WriterSettings Writer { get; set; } = new();
    public TwitchClipSettings TwitchClips { get; set; } = new();
    public UploadSettings Upload { get; set; } = new();
    public TabletSettings Tablet { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public HighlightSettings Highlight { get; set; } = new();
    public StoryReelSettings StoryReel { get; set; } = new();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public sealed class WhisperSettings
{
    /// <summary>Whisper model size: tiny, base, small, medium, largeV3Turbo. Larger = more accurate, slower.</summary>
    public string Model { get; set; } = "medium";

    /// <summary>Folder for downloaded Whisper models. Empty = %LOCALAPPDATA%\UCut\models.</summary>
    public string ModelFolder { get; set; } = "";

    /// <summary>Spoken language ("de", "en", ...) or "auto".</summary>
    public string Language { get; set; } = "de";

    /// <summary>
    /// "Instant Clip" for clips from the watched folder (Aitum Vertical): true = subtitles right away,
    /// false = cut without a transcript (much faster), subtitles can be made later in the gallery.
    /// </summary>
    public bool InstantWatch { get; set; } = true;

    /// <summary>Same for clips added by hand and Twitch imports.</summary>
    public bool InstantImport { get; set; } = true;

    /// <summary>Use the graphics card (Vulkan: NVIDIA, AMD, Intel) for speech recognition; falls back to the processor on its own.</summary>
    public bool UseGpu { get; set; } = true;

    /// <summary>When nobody uses the PC (no mouse/keyboard for <see cref="IdleMinutes"/>, no fullscreen game), work with full power.</summary>
    public bool FullPowerWhenIdle { get; set; } = true;

    public int IdleMinutes { get; set; } = 3;
}

public sealed class CaptionSettings
{
    public bool Enabled { get; set; } = true;
    public string Font { get; set; } = "Arial Black";
    public int FontSize { get; set; } = 64;

    /// <summary>Words shown at the same time.</summary>
    public int WordsPerLine { get; set; } = 3;

    /// <summary>Highlight colour of the spoken word as #RRGGBB.</summary>
    public string HighlightColor { get; set; } = "#FFE500";

    /// <summary>Vertical position of the caption centre as a fraction of the video height (0 = top, 1 = bottom).</summary>
    public double VerticalPosition { get; set; } = 0.75;

    /// <summary>Write captions in capital letters.</summary>
    public bool Uppercase { get; set; } = true;

    /// <summary>Hook line: the clip title at the top for the first seconds ("Mit dem Stiefsohn stimmt was nicht ☠️").</summary>
    public bool HookEnabled { get; set; } = true;

    /// <summary>How long the hook line stays (seconds).</summary>
    public double HookSeconds { get; set; } = 3.5;

    /// <summary>Vertical centre of the hook line as a fraction of the height (just under the cam).</summary>
    public double HookVerticalPosition { get; set; } = 0.40;

    public int HookFontSize { get; set; } = 62;

    /// <summary>Look of the captions (see CaptionStyles): "Klassik" uses Font, HighlightColor and Uppercase from here.</summary>
    public string Style { get; set; } = "Klassik";

    /// <summary>Look of the hook line (see CaptionStyles.Hooks).</summary>
    public string HookStyle { get; set; } = "Automatisch";

    /// <summary>Set once the hook style moved from the old default "Klassik" to "Automatisch" (0.15).</summary>
    public bool HookStyleAuto { get; set; }

    /// <summary>Text punch: at the reaction moment the word that is shouted appears big in the middle.</summary>
    public bool TextPunch { get; set; } = true;
}

/// <summary>Background music and the audio tracks of the finished clip.</summary>
public sealed class AudioSettings
{
    /// <summary>Put background music under every new clip (from <see cref="MusicFolder"/>).</summary>
    public bool MusicEnabled { get; set; }

    /// <summary>Empty = %APPDATA%\UCut\Musik. A subfolder named like the game (e.g. "GTA V") wins for that game.</summary>
    public string MusicFolder { get; set; } = "";

    /// <summary>How much quieter the music is than the voice/game (dB). 18 = clearly in the background, 12 = present, 24 = very quiet.</summary>
    public double MusicBelowDb { get; set; } = 18;

    /// <summary>Music gets quieter on its own while someone talks.</summary>
    public bool Ducking { get; set; } = true;

    /// <summary>
    /// Keep the own tracks (OBS: e.g. game, mic, discord) and the music as extra tracks for Premiere.
    /// Track 1 is always the full mix, because players and TikTok only play track 1.
    /// </summary>
    public bool KeepSeparateTracks { get; set; } = true;

    public static string DefaultMusicFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UCut", "Musik");

    public string ResolvedMusicFolder => string.IsNullOrWhiteSpace(MusicFolder) ? DefaultMusicFolder : MusicFolder;
}

public sealed class CutSettings
{
    /// <summary>Cut away silence before the first spoken word when it is longer than this (seconds).</summary>
    public double MaxDeadStartSeconds { get; set; } = 0.8;

    /// <summary>Lead-in kept before the first word (seconds).</summary>
    public double LeadInSeconds { get; set; } = 0.4;

    /// <summary>Hard cap for the clip length (seconds). 0 = no cap.</summary>
    public double MaxLengthSeconds { get; set; } = 60;

    /// <summary>
    /// Longer clips keep their end (Aitum Backtrack: the moment is right before the hotkey).
    /// Off: keep the start, as before 0.8.2.
    /// </summary>
    public bool KeepEndOfLongClips { get; set; } = true;

    /// <summary>
    /// Reaction zoom (big-streamer style): at a clearly loud moment (scream, jumpscare) the cam fills the picture for ~3 s.
    /// UClip decides per clip; off = never.
    /// </summary>
    public bool ReactionZoom { get; set; } = true;

    /// <summary>Jump zoom: at laughs the picture jumps a bit closer for under a second.</summary>
    public bool LaughZoom { get; set; } = true;

    /// <summary>Bildaufteilung for new clips (cam on top as recorded, only cam, only game, cam in the corner).</summary>
    public UCut.Editing.ClipLayout Layout { get; set; } = UCut.Editing.ClipLayout.Standard;

    /// <summary>Video or picture put before every new clip (empty = none). A picture shows for 1.5 s.</summary>
    public string IntroPath { get; set; } = "";

    /// <summary>Video or picture put after every new clip, e.g. "Ganzes Video auf YouTube" (empty = none).</summary>
    public string OutroPath { get; set; } = "";
}

public sealed class LogoSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>PNG with transparency. Empty = the bundled Uleimon logo next to ucut.exe.</summary>
    public string Path { get; set; } = "";

    /// <summary>Logo width as a fraction of the video width.</summary>
    public double WidthFraction { get; set; } = 0.33;

    /// <summary>
    /// Centre of the logo as fractions of the video size. Null = find the lower edge of the facecam automatically.
    /// For Ulei's Aitum layout the name plate sits at about x 0.49, y 0.312.
    /// </summary>
    public double? CenterX { get; set; } = 0.49;
    public double? CenterY { get; set; } = 0.312;

    /// <summary>
    /// Where the lower edge of the facecam (incl. name plate) is in Ulei's layout, as a fraction of the height.
    /// Every clip is checked against it: if the clip's cam edge is elsewhere, the logo moves to the real edge and nothing is painted over.
    /// </summary>
    public double ExpectedCamEdge { get; set; } = 0.331;

    /// <summary>
    /// Where the game picture starts in Ulei's upright layout (below the name plate and the logo), as a fraction of the height.
    /// Used by the layouts "Nur Spiel" and "Cam in der Ecke".
    /// </summary>
    public double GameTop { get; set; } = 0.52;

    public double CamEdgeTolerance { get; set; } = 0.03;

    /// <summary>Logo height (centre, fraction of the height) for clips without cam: near the top instead of in the middle of the game.</summary>
    public double NoCamCenterY { get; set; } = 0.1;

    /// <summary>
    /// Optional box (fractions of the video size) painted over before the logo is drawn,
    /// so an old name like KREATIVLOS cannot shine through.
    /// </summary>
    public CoverBox? Cover { get; set; } = new() { X = 0.363, Y = 0.295, Width = 0.255, Height = 0.032, Color = "#2B2122" };
}

/// <summary>What happens with clips that are not vertical (e.g. 16:9 clips you load into UCut yourself).</summary>
public sealed class ReframeSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// split = find the cam, put it on top and the game below; crop = fill the screen and cut the sides away;
    /// blur = whole picture with blurred background.
    /// </summary>
    public UCut.Editing.ReframeMode Mode { get; set; } = UCut.Editing.ReframeMode.Split;

    /// <summary>What split does when no cam is found: crop or blur.</summary>
    public UCut.Editing.ReframeMode FallbackMode { get; set; } = UCut.Editing.ReframeMode.Crop;

    /// <summary>
    /// Fixed cam position in your landscape layout (fractions of the picture). Null = find it automatically in every clip.
    /// Example bottom right: { "x": 0.74, "y": 0.72, "width": 0.25, "height": 0.26 }.
    /// </summary>
    public UCut.Editing.NormRect? CamRect { get; set; }

    /// <summary>The cam strip on top takes at most this share of the height.</summary>
    public double MaxCamHeight { get; set; } = 0.45;

    /// <summary>For crop and the game part of split: which part stays (0 = left, 0.5 = middle, 1 = right).</summary>
    public double FocusX { get; set; } = 0.5;

    public int TargetWidth { get; set; } = 1080;
    public int TargetHeight { get; set; } = 1920;
}

public sealed class CoverBox
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string Color { get; set; } = "#000000";
}

public sealed class GameSettings
{
    /// <summary>Twitch login name of the channel whose category is used (e.g. "uleimon").</summary>
    public string TwitchChannel { get; set; } = "";

    /// <summary>Twitch app client id (dev.twitch.tv). Without id and secret the Twitch check is skipped.</summary>
    public string TwitchClientId { get; set; } = "";

    /// <summary>Twitch app client secret. Can also be set via the UCUT_TWITCH_SECRET environment variable.</summary>
    public string TwitchClientSecret { get; set; } = "";

    /// <summary>Running process (without .exe) to game name. Checked when Twitch gives no answer.</summary>
    public Dictionary<string, string> Processes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GTA5"] = "GTA V",
        ["GTA5_Enhanced"] = "GTA V",
        ["FiveM"] = "GTA V",
        ["FiveM_GTAProcess"] = "GTA V",
        ["javaw"] = "Minecraft",
        ["Minecraft.Windows"] = "Minecraft",
        ["VALORANT-Win64-Shipping"] = "Valorant",
        ["FortniteClient-Win64-Shipping"] = "Fortnite",
        ["cs2"] = "Counter-Strike 2",
        ["RocketLeague"] = "Rocket League",
    };

    /// <summary>Twitch category name to a shorter folder name.</summary>
    public Dictionary<string, string> Aliases { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Grand Theft Auto V"] = "GTA V",
        ["Just Chatting"] = "Just Chatting",
    };

    /// <summary>Hashtags per game folder name, used in titles and descriptions.</summary>
    public Dictionary<string, string[]> Hashtags { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GTA V"] = ["#gta5", "#gtarp", "#gtaonline"],
        ["Minecraft"] = ["#minecraft"],
    };

    /// <summary>Hashtags that go under every clip.</summary>
    public string[] CommonHashtags { get; set; } = ["#twitchclips", "#streamer", "#fyp"];

    /// <summary>Folder for clips whose game is unknown.</summary>
    public string UnknownFolder { get; set; } = "Unsortiert";
}

public sealed class WriterSettings
{
    /// <summary>Use Claude for funniness score, titles and hashtags (needs ANTHROPIC_API_KEY).</summary>
    public bool UseClaude { get; set; } = true;

    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>Without an API key: write titles, hook and hashtags through Claude Code (subscription). Uses some of the subscription per clip.</summary>
    public bool UseClaudeCode { get; set; }

    /// <summary>Channel name used in descriptions.</summary>
    public string ChannelName { get; set; } = "Uleimon";

    /// <summary>Let Claude look up hashtags trending this week per game (web search, cached 3 days per game).</summary>
    public bool TrendHashtags { get; set; } = true;

    /// <summary>Make a preview picture for YouTube (funniest moment + title) and upload it with the video.</summary>
    public bool YouTubeThumbnail { get; set; } = true;
}

/// <summary>Old Twitch clips of the channel: search, pre-filter for funny ones, download and process (ucut twitch).</summary>
public sealed class TwitchClipSettings
{
    /// <summary>Oldest clip date (yyyy-MM-dd).</summary>
    public string Since { get; set; } = "2020-01-01";

    /// <summary>Newest clip date (yyyy-MM-dd), empty = today.</summary>
    public string Until { get; set; } = "";

    /// <summary>Only load clips that look funny (title words or many views). false = load every clip.</summary>
    public bool OnlyFunny { get; set; } = true;

    /// <summary>Share of the most watched clips that always count as candidates (0.25 = top quarter).</summary>
    public double TopViewsShare { get; set; } = 0.25;

    /// <summary>Clips with fewer views are skipped.</summary>
    public int MinViews { get; set; }

    /// <summary>At most this many clips per run, best candidates first (0 = no limit).</summary>
    public int MaxClips { get; set; }

    /// <summary>Path to yt-dlp. "yt-dlp" means: take it from PATH.</summary>
    public string YtDlpPath { get; set; } = "yt-dlp";

    /// <summary>Where the original downloads are kept. Empty = outputFolder\_Twitch-Originale.</summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>Words in a clip title that hint at a funny moment (case does not matter).</summary>
    public List<string> FunnyWords { get; set; } =
    [
        "lol", "xd", "haha", "hahaha", "lach", "lustig", "witzig", "fail", "wtf", "bruh", "rage", "ausraster", "eskal",
        "digga", "alter", "bro", "cringe", "peinlich", "troll", "prank", "unnötig", "random", "sus", "omg", "nein",
        "warum", "was zur", "😂", "🤣", "💀", "😭",
    ];
}

/// <summary>
/// Developer apps for uploading. Every platform only lets programs upload through an app the user registers once
/// (like the Twitch app). The connected accounts themselves live in accounts.json.
/// </summary>
public sealed class UploadSettings
{
    /// <summary>Show the step-by-step window after "Hochladen" (by hand). Off = "nie wieder anzeigen".</summary>
    public bool ShowUploadHint { get; set; } = true;

    /// <summary>Port for the sign-in answer: register http://127.0.0.1:PORT/callback/ as redirect address.</summary>
    public int CallbackPort { get; set; } = 53682;

    public string YouTubeClientId { get; set; } = "";
    public string YouTubeClientSecret { get; set; } = "";

    /// <summary>private, unlisted or public. Apps not checked by Google can only upload private videos.</summary>
    public string YouTubePrivacy { get; set; } = "private";

    /// <summary>YouTube category, 20 = Gaming.</summary>
    public string YouTubeCategory { get; set; } = "20";

    public string TikTokClientKey { get; set; } = "";
    public string TikTokClientSecret { get; set; } = "";

    /// <summary>inbox: the clip lands as draft in the TikTok app and is posted there. direct: posted at once (private until TikTok checked the app).</summary>
    public string TikTokMode { get; set; } = "inbox";

    public string InstagramAppId { get; set; } = "";
    public string InstagramAppSecret { get; set; } = "";

    /// <summary>Instagram only allows https redirects; the browser ends on this address and the user pastes it into UCut.</summary>
    public string InstagramRedirectUri { get; set; } = "https://localhost/";

    public string GraphApiVersion { get; set; } = "v24.0";
}

/// <summary>The tablet companion app: UCut shares the clips in the home network (WLAN), protected by a code.</summary>
public sealed class TabletSettings
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 53790;

    /// <summary>Six digits the tablet has to type in once. Made when the tablet connection is switched on.</summary>
    public string Code { get; set; } = "";
}

/// <summary>"Zeitraffer-Highlight": one short video from a whole gameplay video.</summary>
public sealed class HighlightSettings
{
    /// <summary>Ask "Clips or Zeitraffer-Highlight?" whenever videos are added.</summary>
    public bool AskOnImport { get; set; } = true;

    /// <summary>Last choice on the import page: "clips" or "highlight".</summary>
    public string Mode { get; set; } = "clips";

    /// <summary>About how long the highlight video gets.</summary>
    public int Seconds { get; set; } = 60;
}

/// <summary>"Story-Reel" after Ulei's Auto-Schnitt instructions: one story per raw video, cut tight, with punch-ins, hook and end card.</summary>
public sealed class StoryReelSettings
{
    /// <summary>Main folder for story reels with Rohvideo, Fertig, Storyboards and _Werkzeug in it (empty = the output folder), e.g. G:\Clips.</summary>
    public string Folder { get; set; } = "";

    /// <summary>Folder with the raw videos (empty = "Rohvideo" in <see cref="Folder"/>). UClip never changes anything in it.</summary>
    public string RawFolder { get; set; } = "";

    /// <summary>Look for new raw videos every 10 minutes while UClip is idle.</summary>
    public bool AutoCheck { get; set; }

    /// <summary>Own sound effects (pop, whoosh, boom ...). Ulei 2026-12-25: off, they sounded the same in every video.</summary>
    public bool Sounds { get; set; }

    /// <summary>Only silences longer than this (seconds) are cut out. Ulei 2026-12-25: fewer cuts, only long silences.</summary>
    public double CutSilenceOver { get; set; } = 1.5;
}
