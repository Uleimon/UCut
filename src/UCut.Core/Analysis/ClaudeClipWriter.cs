using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace UCut.Analysis;

/// <summary>
/// Lets Claude rate how funny the clip is (also without context) and write title, captions and hashtags.
/// Needs the ANTHROPIC_API_KEY environment variable. On any error UCut falls back to <see cref="TemplateClipWriter"/>.
/// </summary>
public sealed class ClaudeClipWriter(string model) : IClipWriter
{
    internal const string SystemPrompt =
        """
        Du hilfst einem deutschen Twitch-Streamer, kurze vertikale Clips für TikTok, YouTube Shorts und Instagram Reels zu veröffentlichen.
        Du bekommst ein paar Standbilder aus dem Clip (in zeitlicher Reihenfolge), das Transkript, das Spiel und die Länge.
        Bewerte ehrlich, wie lustig bzw. unterhaltsam der Clip für Fremde ohne Vorwissen ist (0 = gar nicht, 10 = sehr).
        Schreibe danach Texte im Ton des Streamers: locker, Deutsch, keine Clickbait-Lügen, nichts erfinden, was weder auf den Bildern zu sehen noch im Transkript zu hören ist.
        - title: eine HOOK, die genau diesen Clip beschreibt und neugierig macht (was passiert, was ist das Lustige/Krasse daran),
          max. 60 Zeichen, gern mit einem passenden Emoji. Kein allgemeiner Satz wie "Das ging schief", kein "<Spiel> Clip".
          Gute Beispiele: "Er dachte wirklich, ich seh ihn nicht 💀", "Wer parkt bitte SO? 😭", "Mein Auto hatte andere Pläne 🚗💥".
        - tiktok_caption: Titel plus 3 bis 6 Hashtags in einer Zeile, max. 150 Zeichen.
        - youtube_title: max. 90 Zeichen, endet mit #shorts.
        - youtube_description: 1 bis 2 Sätze, dann eine Zeile "Live auf Twitch: <Kanal>", dann die Hashtags.
        - screen_hook: der Text, der in den ersten Sekunden GROSS oben im Video steht. Er muss zum Inhalt UND zur Stimmung des Clips passen:
          Horror/Schreck → Horror-Hook ("Da stand plötzlich jemand hinter mir 😨"), lustig → lustiger Hook,
          spannende oder zusammenhängende Erzählung → ein Hook, der neugierig auf die Geschichte macht ("Wie ich fast meinen Job verloren hab"),
          Wut/Rage → Rage-Hook, krasser Spielmoment → was passiert ist. Er beschreibt genau DIESEN Clip (wer macht/erzählt was), max. 40 Zeichen, höchstens ein Emoji.
          VERBOTEN sind allgemeine Reaktions-Sätze ohne Inhalt: "Ich kann nicht mehr", "Ich konnte nicht mehr", "Ich lag am Boden", "Ich sterbe",
          "Bruder was", "Das ging schief", "Wie bitte?" und ähnliche, und nie eine Reaktion behaupten, die im Clip nicht zu sehen/hören ist.
          Nichts Lustiges behaupten, wenn der Clip ernst ist. Leer lassen ("") nur, wenn wirklich nichts passiert und nichts erzählt wird.
          Wenn frühere Clips aus demselben Stream genannt sind und dieser Clip dasselbe Gespräch fortsetzt: einen Hook, der dazu passt und es weiterführt
          (z. B. "Teil 2: …" oder der nächste Schritt der Geschichte), nicht etwas, das so tut, als wäre es ein neues, anderes Thema.
        - mood: die Stimmung des Clips, genau eins von: lustig, horror, spannend (Erzählung, Geschichte, Spannung), wut (Rage), krass (krasser Spielmoment), ruhig.
        - hashtags: 3 bis 8 Hashtags inklusive #, kleingeschrieben, passend zu Spiel und zu dem, was im Clip passiert (z. B. #fail, #autounfall, #verfolgungsjagd). Die vorgegebenen Spiel-Hashtags gehören dazu.
        """;

    private static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[]
            { "funniness", "funniness_reason", "title", "screen_hook", "mood", "tiktok_caption", "youtube_title", "youtube_description", "hashtags" }),
        ["properties"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["funniness"] = new { type = "integer" },
            ["funniness_reason"] = new { type = "string" },
            ["title"] = new { type = "string" },
            ["screen_hook"] = new { type = "string" },
            ["mood"] = new { type = "string", @enum = new[] { "lustig", "horror", "spannend", "wut", "krass", "ruhig" } },
            ["tiktok_caption"] = new { type = "string" },
            ["youtube_title"] = new { type = "string" },
            ["youtube_description"] = new { type = "string" },
            ["hashtags"] = new { type = "array", items = new { type = "string" } },
        }),
    };

    public static bool IsAvailable =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));

    public async Task<ClipText> WriteAsync(ClipContext context, CancellationToken ct = default)
    {
        AnthropicClient client = new();
        var prompt = UserPrompt(context);

        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 2000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = SystemPrompt,
            OutputConfig = new BetaOutputConfig
            {
                Effort = "low",
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            Messages = [new BetaUserMessageParam { Content = Content(prompt, context.Frames) }],
        }, ct).ConfigureAwait(false);

        if (response.StopReason == "refusal")
        {
            throw new InvalidOperationException("Claude hat die Anfrage abgelehnt.");
        }

        var json = string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        return Parse(json);
    }

    internal static string UserPrompt(ClipContext context) =>
        $"""
                Spiel: {context.Game}
                Länge: {context.DurationSeconds:0} Sekunden
                Kanal: {context.ChannelName}
                Vorgegebene Spiel-Hashtags: {string.Join(' ', context.GameHashtags)}
                Allgemeine Hashtags: {string.Join(' ', context.CommonHashtags)}
                Gerade beliebte Hashtags zum Spiel (1 bis 2 davon mitnehmen, wenn sie passen): {(context.TrendHashtags is { Count: > 0 } trends ? string.Join(' ', trends) : "(keine)")}
                Lacher im Ton erkannt: {context.Laughs} (Hinweis für die Lustigkeit, Lachen im Clip ist meist ein gutes Zeichen)
                Frühere Clips aus demselben Stream kurz davor: {(context.EarlierClips.Count == 0 ? "(keine)" : "\n" + string.Join("\n", context.EarlierClips.Select(e => "- " + e)))}

                Transkript:
                {(string.IsNullOrWhiteSpace(context.Transcript) ? "(es wird nichts gesagt)" : context.Transcript)}
                """;

    /// <summary>Stills first, then the text (pictures before the question work best).</summary>
    private static List<BetaContentBlockParam> Content(string prompt, IReadOnlyList<string>? frames)
    {
        var blocks = new List<BetaContentBlockParam>();
        foreach (var frame in frames ?? [])
        {
            if (File.Exists(frame))
            {
                blocks.Add(new BetaImageBlockParam
                {
                    Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(File.ReadAllBytes(frame)), MediaType = "image/jpeg" },
                });
            }
        }

        blocks.Add(new BetaTextBlockParam { Text = prompt });
        return blocks;
    }

    internal static ClipText Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var tags = r.GetProperty("hashtags").EnumerateArray()
            .Select(t => t.GetString() ?? "")
            .Where(t => t.Length > 1)
            .Select(t => t.StartsWith('#') ? t : "#" + t)
            .ToList();
        return new ClipText(
            r.GetProperty("title").GetString() ?? "",
            r.GetProperty("tiktok_caption").GetString() ?? "",
            r.GetProperty("youtube_title").GetString() ?? "",
            r.GetProperty("youtube_description").GetString() ?? "",
            tags,
            Math.Clamp(r.GetProperty("funniness").GetInt32(), 0, 10),
            r.GetProperty("funniness_reason").GetString(),
            "Claude")
        {
            ScreenHook = CleanHook(r.TryGetProperty("screen_hook", out var h) ? h.GetString() : null),
            Mood = r.TryGetProperty("mood", out var mood) ? mood.GetString() : null,
        };
    }

    private static readonly string[] EmptyPhrases =
    [
        "kann nicht mehr", "konnte nicht mehr", "am boden", "auf dem boden", "ich sterbe", "ich bin tot", "bruder was", "ging schief", "wie bitte",
    ];

    /// <summary>Empty or a contentless reaction phrase = no on-screen hook.</summary>
    internal static string? CleanHook(string? hook)
    {
        var h = hook?.Trim() ?? "";
        if (h.Length == 0 || EmptyPhrases.Any(p => h.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return h.Length > 60 ? h[..60].TrimEnd() : h;
    }
}
