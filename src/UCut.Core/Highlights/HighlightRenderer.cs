using System.Globalization;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using UCut.Media;

namespace UCut.Highlights;

/// <summary>
/// Builds the condensed video (still in the source format) from a <see cref="HighlightPlan"/>: every part is encoded
/// on its own (time-lapse parts sped up and silent), then all parts are joined without re-encoding.
/// The normal UClip pipeline then turns it into the 9:16 clip with subtitles, logo, hook and music.
/// </summary>
public static class HighlightRenderer
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>ffmpeg arguments for one part. All parts share codec, size, frame rate and audio layout so they can be joined.</summary>
    public static List<string> PartArgs(string video, VideoInfo info, HighlightPart part, string output)
    {
        var fps = Math.Clamp(info.FrameRate, 10, 60).ToString("0.###", Ci);
        var tracks = Math.Max(1, info.AudioTracks.Count);
        var args = new List<string> { "-v", "error", "-y" };
        if (part.Fast && part.Speed >= 90)
        {
            // very long time-lapse: only key frames are needed, which is much faster to read
            args.AddRange(["-skip_frame", "nokey"]);
        }

        args.AddRange(["-ss", part.Start.ToString("0.###", Ci), "-t", part.SourceSeconds.ToString("0.###", Ci), "-i", video]);
        var outSeconds = part.OutputSeconds.ToString("0.###", Ci);
        if (part.Fast || !info.HasAudio)
        {
            args.AddRange(["-f", "lavfi", "-t", outSeconds, "-i", "anullsrc=r=48000:cl=stereo"]);
        }

        args.AddRange(["-map", "0:v:0"]);
        for (var a = 0; a < tracks; a++)
        {
            args.AddRange(["-map", part.Fast || !info.HasAudio ? "1:a:0" : $"0:a:{a}"]);
        }

        var speed = part.Fast ? $"setpts=(PTS-STARTPTS)/{part.Speed.ToString("0.####", Ci)}," : "setpts=PTS-STARTPTS,";
        args.AddRange(["-vf", $"{speed}fps={fps},format=yuv420p", "-t", outSeconds]);
        for (var a = 0; a < info.AudioTracks.Count; a++)
        {
            args.AddRange([$"-metadata:s:a:{a}", $"title={info.AudioTracks[a]}"]);
        }

        args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-threads", Gentle.EncoderThreads,
                       "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", output]);
        return args;
    }

    /// <summary>Encodes all parts and joins them into <paramref name="output"/> (.mkv).</summary>
    public static async Task BuildAsync(string ffmpegPath, string video, VideoInfo info, HighlightPlan plan, string output, Action<int, int>? progress, CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("uclip-highlight-");
        try
        {
            var list = new List<string>();
            for (var i = 0; i < plan.Parts.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(i, plan.Parts.Count);
                var file = Path.Combine(dir.FullName, $"part{i:000}.mkv");
                await ProcessRunner.RunCheckedAsync(ffmpegPath, PartArgs(video, info, plan.Parts[i], file), ct: ct).ConfigureAwait(false);
                list.Add($"file '{file.Replace("\\", "/", StringComparison.Ordinal).Replace("'", "'\\''", StringComparison.Ordinal)}'");
            }

            var listFile = Path.Combine(dir.FullName, "parts.txt");
            await File.WriteAllLinesAsync(listFile, list, ct).ConfigureAwait(false);
            await ProcessRunner.RunCheckedAsync(ffmpegPath,
                ["-v", "error", "-y", "-f", "concat", "-safe", "0", "-i", listFile, "-map", "0", "-c", "copy", output], ct: ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                dir.Delete(true);
            }
            catch (IOException)
            {
                // temp files only
            }
        }
    }
}

/// <summary>Lets Claude pick the scenes that make the best short video (text only, cheap).</summary>
public sealed class ClaudeSceneRanker(string model)
{
    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "picks" }),
        ["properties"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["picks"] = new { type = "array", items = new { type = "integer" } },
        }),
    };

    /// <summary>Scene indexes, best first.</summary>
    public async Task<List<int>> RankAsync(IReadOnlyList<HighlightScene> scenes, string game, double targetSeconds, string? wish, CancellationToken ct = default)
    {
        var lines = scenes.Select((s, i) =>
            $"Szene {i} ({TimeSpan.FromSeconds(s.Start):h\\:mm\\:ss}, {s.Seconds:0} s, erkannt: {s.Why}): {(s.Text.Length > 400 ? s.Text[..400] + " …" : s.Text)}");
        var prompt = $"""
            Aus einer Gameplay-Aufnahme ({game}) soll EIN kurzes TikTok-Video von etwa {targetSeconds:0} Sekunden werden:
            die wichtigsten Szenen laufen normal mit Untertiteln, dazwischen läuft das Spiel im Zeitraffer.
            Hier sind alle Szenen, in denen geredet wird oder es laut wird (Lachen, Schreien):

            {string.Join('\n', lines)}

            Wähle die Szenen, die zusammen das beste, unterhaltsamste Video ergeben: lustige, spannende, emotionale Momente,
            gute Sprüche, Reaktionen und alles, was eine kleine Geschichte erzählt. Lass Langweiliges weg (Menü, Technik, Selbstgespräche ohne Inhalt).
            {(string.IsNullOrWhiteSpace(wish) ? "" : $"Wunsch des Streamers, was rein soll: \"{wish}\".")}
            Gib die ids in der Reihenfolge an, wie wichtig sie sind, die wichtigste zuerst. Lieber etwas mehr als zu wenig.
            """;
        AnthropicClient client = new();
        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 2000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig { Effort = "low", Format = new BetaJsonOutputFormat { Schema = Schema } },
            Messages = [new BetaUserMessageParam { Content = prompt }],
        }, ct).ConfigureAwait(false);
        if (response.StopReason == "refusal")
        {
            throw new InvalidOperationException("Claude hat die Anfrage abgelehnt.");
        }

        return ParsePicks(string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text)), scenes.Count);
    }

    internal static List<int> ParsePicks(string json, int count)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("picks").EnumerateArray().Select(p => p.GetInt32()).Where(i => i >= 0 && i < count).Distinct().ToList();
    }
}
