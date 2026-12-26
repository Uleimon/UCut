using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using UCut.Transcription;

namespace UCut.Analysis;

/// <summary>A good stretch of a long video: Start/End in seconds of the video, Peak = the moment itself.</summary>
public sealed record Moment(double Peak, double Start, double End, double Score, string Why);

/// <summary>
/// Finds clip-worthy moments in a long video (stream recording, VOD) from the sound alone:
/// laughs and moments that are clearly louder than the rest (screams, rage, cheering).
/// </summary>
public static class MomentFinder
{
    /// <summary>Seconds kept before the moment (the build-up) and after it (the reaction).</summary>
    public const double Before = 25;
    public const double After = 8;

    /// <summary>
    /// Moments in one stretch of sound. <paramref name="offset"/> = where the stretch starts in the video.
    /// </summary>
    public static List<Moment> Scan(ReadOnlySpan<short> pcm, int sampleRate, double offset)
    {
        var found = new List<Moment>();
        var laughs = LaughDetector.Detect(pcm, sampleRate, new Transcript([]));
        foreach (var t in laughs.Moments)
        {
            found.Add(new Moment(offset + t, 0, 0, 2, "Lachen"));
        }

        // Loudness in 0.5 s steps; a peak counts when it is clearly above the typical level.
        var step = sampleRate / 2;
        var levels = new List<double>();
        for (var i = 0; i + step <= pcm.Length; i += step)
        {
            double sum = 0;
            foreach (var s in pcm.Slice(i, step))
            {
                sum += (double)s * s;
            }

            levels.Add(Math.Sqrt(sum / step));
        }

        if (levels.Count > 20)
        {
            var sorted = levels.Order().ToList();
            var median = Math.Max(150, sorted[sorted.Count / 2]);
            for (var i = 1; i < levels.Count - 1; i++)
            {
                var ratio = levels[i] / median;
                if (ratio >= 4 && levels[i] >= 5000 && levels[i] >= levels[i - 1] && levels[i] >= levels[i + 1])
                {
                    found.Add(new Moment(offset + i * 0.5 + 0.25, 0, 0, Math.Min(3, ratio / 3), "deutlich lauter (Schrei oder Ausraster)"));
                }
            }
        }

        return found;
    }

    /// <summary>
    /// The best <paramref name="max"/> moments that do not overlap, each with its stretch (build-up before, reaction after), in video order.
    /// Laughs and loud moments close together add up.
    /// </summary>
    public static List<Moment> Pick(IEnumerable<Moment> raw, double duration, int max)
    {
        // Merge everything within 6 s: a scream followed by laughing is one moment, and a strong one.
        var merged = new List<Moment>();
        foreach (var m in raw.OrderBy(m => m.Peak))
        {
            if (merged.Count > 0 && m.Peak - merged[^1].Peak < 6)
            {
                var last = merged[^1];
                var why = last.Why.Contains(m.Why, StringComparison.Ordinal) ? last.Why : $"{last.Why} + {m.Why}";
                merged[^1] = last with { Score = last.Score + m.Score, Why = why };
            }
            else
            {
                merged.Add(m);
            }
        }

        var chosen = new List<Moment>();
        foreach (var m in merged.OrderByDescending(m => m.Score))
        {
            var start = Math.Max(0, m.Peak - Before);
            var end = Math.Min(duration, m.Peak + After);
            if (end - start < 8 || chosen.Any(c => start < c.End && end > c.Start))
            {
                continue;
            }

            chosen.Add(m with { Start = Math.Round(start, 2), End = Math.Round(end, 2) });
            if (chosen.Count >= max)
            {
                break;
            }
        }

        return chosen.OrderBy(m => m.Start).ToList();
    }
}

/// <summary>
/// Lets Claude pick the moments that fit the wish ("wo ich mich erschrecke", "Autounfälle") from stills of each candidate.
/// Needs the ANTHROPIC_API_KEY environment variable.
/// </summary>
public sealed class ClaudeMomentPicker(string model)
{
    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "picks" }),
        ["properties"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["picks"] = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "id", "reason" },
                    properties = new Dictionary<string, object> { ["id"] = new { type = "integer" }, ["reason"] = new { type = "string" } },
                },
            },
        }),
    };

    /// <summary>Candidate ids (0-based) in the order Claude likes them, best first, with a short reason.</summary>
    public async Task<List<(int Id, string Reason)>> RankAsync(string wish, string game, IReadOnlyList<Moment> candidates, IReadOnlyList<IReadOnlyList<string>> frames, int max, CancellationToken ct = default)
    {
        AnthropicClient client = new();
        var blocks = new List<BetaContentBlockParam>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            blocks.Add(new BetaTextBlockParam { Text = $"Moment {i}: bei {TimeSpan.FromSeconds(c.Peak):h\\:mm\\:ss}, erkannt: {c.Why}. Standbilder:" });
            foreach (var f in frames[i].Where(File.Exists))
            {
                blocks.Add(new BetaImageBlockParam
                {
                    Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false)), MediaType = "image/jpeg" },
                });
            }
        }

        blocks.Add(new BetaTextBlockParam
        {
            Text = $"""
                    Das sind Kandidaten aus einer langen Stream-Aufnahme ({game}), gefunden über den Ton (Lachen, laute Stellen).
                    Der Streamer wünscht sich Clips zu: "{wish}"
                    Wähle höchstens {max} Momente, die am besten zu diesem Wunsch passen und als kurzer Clip für Fremde funktionieren, den besten zuerst.
                    Nimm nur Momente, die zum Wunsch passen könnten; lieber weniger als unpassende. Gib die id und einen kurzen deutschen Grund an.
                    """,
        });

        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 2000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig { Effort = "low", Format = new BetaJsonOutputFormat { Schema = Schema } },
            Messages = [new BetaUserMessageParam { Content = blocks }],
        }, ct).ConfigureAwait(false);

        if (response.StopReason == "refusal")
        {
            throw new InvalidOperationException("Claude hat die Anfrage abgelehnt.");
        }

        return ParsePicks(string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text)), candidates.Count);
    }

    internal static List<(int Id, string Reason)> ParsePicks(string json, int count)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("picks").EnumerateArray()
            .Select(p => (Id: p.GetProperty("id").GetInt32(), Reason: p.GetProperty("reason").GetString() ?? ""))
            .Where(p => p.Id >= 0 && p.Id < count)
            .DistinctBy(p => p.Id)
            .ToList();
    }
}
