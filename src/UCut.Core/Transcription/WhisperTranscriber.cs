using System.Text;
using System.Text.RegularExpressions;
using Whisper.net;
using Whisper.net.Ggml;
using UCut.Settings;

namespace UCut.Transcription;

/// <summary>Local speech recognition with whisper.cpp (Whisper.net). The model is downloaded on first use.</summary>
public sealed class WhisperTranscriber(WhisperSettings settings, Action<string>? log = null, bool dtw = true) : ITranscriber
{
    public async Task<Transcript> TranscribeAsync(string wav16kMono, CancellationToken ct = default)
    {
        var type = ParseModel(settings.Model);
        var modelPath = await EnsureModelAsync(ct).ConfigureAwait(false);

        if (!settings.UseGpu)
        {
            Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder = [Whisper.net.LibraryLoader.RuntimeLibrary.Cpu, Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx];
        }

        // DTW timestamps give usable per-word times; the plain token timestamps of whisper.cpp drift by seconds.
        using var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions
        {
            UseGpu = settings.UseGpu,
            UseDtwTimeStamps = dtw,
            HeadsPreset = dtw ? HeadsFor(type) : WhisperAlignmentHeadsPreset.None,
        });

        // Beam search: with greedy decoding whisper.cpp tends to invent things like *Kreis* "..." on game audio.
        var builder = factory.CreateBuilder().WithTokenTimestamps();
        builder = (WhisperProcessorBuilder)builder.WithBeamSearchSamplingStrategy(_ => { });
        builder = settings.Language is "" or "auto" ? builder.WithLanguageDetection() : builder.WithLanguage(settings.Language);

        await using var processor = builder.Build();
        await using var stream = File.OpenRead(wav16kMono);
        var tokens = new List<RawToken>();
        await foreach (var seg in processor.ProcessAsync(stream, ct).ConfigureAwait(false))
        {
            foreach (var t in seg.Tokens)
            {
                var start = t.DtwTimestamp >= 0 ? t.DtwTimestamp / 100.0 : t.Start / 100.0;
                tokens.Add(new RawToken(t.Text ?? "", start));
            }
        }

        LoadedRuntime = Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary?.ToString();
        return new Transcript(BuildWords(tokens));
    }

    /// <summary>Which whisper.cpp library ran (Vulkan, Cuda, Cpu, ...), for the log.</summary>
    public static string? LoadedRuntime { get; private set; }

    internal sealed record RawToken(string Text, double Time);

    /// <summary>DTW marks the time a token is spoken a little late; shift words slightly earlier.</summary>
    internal const double DtwLeadSeconds = 0.12;

    /// <summary>
    /// Glues whisper tokens into words: a token starting with a space starts a new word, other tokens
    /// ("redit" after " K") continue the current word. Special tokens ([_BEG_], [_TT_123]) and
    /// non-speech markers (*Lachen*, [Musik], (lacht)) are dropped.
    /// </summary>
    internal static List<Word> BuildWords(IReadOnlyList<RawToken> tokens)
    {
        var words = new List<(string Text, double Start, double LastTokenTime)>();
        foreach (var token in tokens)
        {
            if (token.Text.StartsWith("[_", StringComparison.Ordinal) || token.Text.Length == 0)
            {
                continue;
            }

            var startsWord = token.Text.StartsWith(' ') || words.Count == 0;
            var text = token.Text.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (startsWord)
            {
                words.Add((text, Math.Max(0, token.Time - DtwLeadSeconds), token.Time));
            }
            else if (words.Count > 0)
            {
                var last = words[^1];
                words[^1] = (last.Text + text, last.Start, token.Time);
            }
        }

        var result = new List<Word>();
        char? closing = null; // inside a marker over several words: "[Video von Einstein im Hintergrund]"
        for (var i = 0; i < words.Count; i++)
        {
            var (text, start, lastTime) = words[i];
            var clean = text.Trim('"', '\u201E', '\u201C');
            if (closing is { } open)
            {
                if (clean.Contains(open))
                {
                    closing = null;
                }

                continue;
            }

            if (clean.Length > 0 && clean[0] is '[' or '(' or '*')
            {
                var close = clean[0] switch { '[' => ']', '(' => ')', _ => '*' };
                if (clean.IndexOf(close, 1) < 0)
                {
                    closing = close;
                }

                continue;
            }

            if (IsNonSpeechMarker(clean))
            {
                continue;
            }

            var end = i + 1 < words.Count ? Math.Min(words[i + 1].Start, lastTime + 0.4) : lastTime + 0.3;
            if (result.Count > 0 && start < result[^1].Start)
            {
                start = result[^1].Start; // keep times monotonic
            }

            result.Add(new Word(clean, start, Math.Max(end, start + 0.05)));
        }

        return CutRepeats(RemoveHallucinations(result));
    }

    /// <summary>
    /// Lines Whisper invents on music or silence because German TV subtitles end with them
    /// ("Untertitel im Auftrag des ZDF für funk, 2017", "Untertitelung des ZDF, 2020", "Amara.org"). Nobody says these on stream.
    /// </summary>
    private static readonly Regex[] Hallucinations =
    [
        new(@"\bUntertitel(ung|ungen)?\b[^.!?]{0,80}?\b(ZDF|ARD|funk|WDR|NDR|SWR|MDR|BR|HR|RBB|SR|Amara|Auftrag|Community|Mitglieder)\b[^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(im Auftrag (des|der) (ZDF|ARD)|(ZDF|funk)[ ,]+20\d\d)\b[^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bAmara\.org\b[^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bCopyright\b[^.!?]{0,20}\b(WDR|NDR|SWR|ZDF|ARD|BR|MDR)\b[^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(Subtitles|Untertitel) (by|von) [^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    /// <summary>Drops the words of known Whisper hallucinations (see <see cref="Hallucinations"/>).</summary>
    internal static List<Word> RemoveHallucinations(List<Word> words)
    {
        var text = new StringBuilder();
        var starts = new List<int>();
        foreach (var w in words)
        {
            starts.Add(text.Length);
            text.Append(w.Text).Append(' ');
        }

        var drop = new bool[words.Count];
        var all = text.ToString();
        foreach (var regex in Hallucinations)
        {
            foreach (Match m in regex.Matches(all))
            {
                for (var i = 0; i < words.Count; i++)
                {
                    var from = starts[i];
                    var to = from + words[i].Text.Length;
                    if (from < m.Index + m.Length && to > m.Index)
                    {
                        drop[i] = true;
                    }
                }
            }
        }

        return words.Where((_, i) => !drop[i]).ToList();
    }

    /// <summary>
    /// Whisper sometimes gets stuck and repeats the same word or phrase over and over ("ja ja ja ja ja ja ja ...").
    /// More than five repeats in a row are cut down to three.
    /// </summary>
    internal static List<Word> CutRepeats(List<Word> words)
    {
        static string Key(Word w) => new(w.Text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var result = new List<Word>(words);
        for (var n = 1; n <= 4; n++)
        {
            var i = 0;
            while (i + n <= result.Count)
            {
                var repeats = 1;
                while (i + ((repeats + 1) * n) <= result.Count && Enumerable.Range(0, n).All(k => Key(result[i + k]) == Key(result[i + (repeats * n) + k]) && Key(result[i + k]).Length > 0))
                {
                    repeats++;
                }

                if (repeats > 5)
                {
                    result.RemoveRange(i + (3 * n), (repeats - 3) * n);
                }

                i++;
            }
        }

        return result;
    }

    private static bool IsNonSpeechMarker(string text) =>
        text.Length == 0 || IsPunctuationOnly(text) ||
        (text.StartsWith('*') && text.EndsWith('*')) || text.StartsWith('[') || text.StartsWith('(') || text.StartsWith('*');

    private static bool IsPunctuationOnly(string s) => s.All(char.IsPunctuation);

    private static WhisperAlignmentHeadsPreset HeadsFor(GgmlType type) => type switch
    {
        GgmlType.Tiny => WhisperAlignmentHeadsPreset.Tiny,
        GgmlType.Base => WhisperAlignmentHeadsPreset.Base,
        GgmlType.Small => WhisperAlignmentHeadsPreset.Small,
        GgmlType.Medium => WhisperAlignmentHeadsPreset.Medium,
        GgmlType.LargeV3 => WhisperAlignmentHeadsPreset.LargeV3,
        GgmlType.LargeV3Turbo => WhisperAlignmentHeadsPreset.LargeV3Turbo,
        _ => WhisperAlignmentHeadsPreset.None,
    };

    /// <summary>Path of the model file, downloaded first if it is missing.</summary>
    public async Task<string> EnsureModelAsync(CancellationToken ct = default)
    {
        var type = ParseModel(settings.Model);
        var folder = string.IsNullOrWhiteSpace(settings.ModelFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UCut", "models")
            : settings.ModelFolder;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"ggml-{type.ToString().ToLowerInvariant()}.bin");
        if (File.Exists(path))
        {
            return path;
        }

        log?.Invoke($"Lade Whisper-Modell '{type}' herunter (einmalig) ...");
        var tmp = path + ".part";
        await using (var model = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, cancellationToken: ct).ConfigureAwait(false))
        await using (var file = File.Create(tmp))
        {
            await model.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        File.Move(tmp, path, overwrite: true);
        return path;
    }

    internal static GgmlType ParseModel(string name) => name.Trim().ToLowerInvariant() switch
    {
        "tiny" => GgmlType.Tiny,
        "base" => GgmlType.Base,
        "small" => GgmlType.Small,
        "medium" => GgmlType.Medium,
        "large" or "largev3" or "large-v3" => GgmlType.LargeV3,
        "turbo" or "largev3turbo" or "large-v3-turbo" => GgmlType.LargeV3Turbo,
        _ => throw new ArgumentException($"Unbekanntes Whisper-Modell '{name}'. Erlaubt: tiny, base, small, medium, large, turbo."),
    };
}
