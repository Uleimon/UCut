using System.Globalization;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace UCut.Reels;

/// <summary>A contact sheet for Claude: tile k (left to right, top to bottom) shows second <c>First + k * Every</c>.</summary>
public sealed record ContactSheet(string File, string What, double First, double Every, int Columns);

/// <summary>
/// Claude reads the transcript (ICH = Ulei's mic, VC = voice chat) and contact sheets of the facecam and the gameplay,
/// and plans up to two story reels following Ulei's "Auto-Schnitt" instructions. Needs the Claude key.
/// </summary>
public sealed class ClaudeStoryWriter(string model)
{
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

    private static Dictionary<string, object> Obj(Dictionary<string, object> props) => new Dictionary<string, object>
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["required"] = props.Keys.ToArray(),
        ["properties"] = props,
    };

    private static object Arr(object items) => new { type = "array", items };

    private static readonly object Num = new { type = "number" };
    private static readonly object Str = new { type = "string" };
    private static readonly object Range = Obj(new() { ["start"] = Num, ["end"] = Num });

    internal static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = J("object"),
        ["additionalProperties"] = J(false),
        ["required"] = J(new[] { "reels", "skip_reason" }),
        ["properties"] = J(new Dictionary<string, object>
        {
            ["skip_reason"] = Str,
            ["reels"] = Arr(Obj(new()
            {
                ["title"] = Str,
                ["story"] = Str,
                ["hook"] = Arr(Obj(new() { ["text"] = Str, ["color"] = new { type = "string", @enum = new[] { "white", "green" } } })),
                ["emoji"] = new { type = "string", @enum = new[] { "😭", "🫣", "🤡", "🔥", "💀" } },
                ["ranges"] = Arr(Range),
                ["big"] = Arr(Obj(new() { ["start"] = Num, ["end"] = Num, ["shake"] = new { type = "boolean" } })),
                ["slow_zoom"] = Arr(Range),
                ["pointe"] = Arr(Obj(new() { ["time"] = Num, ["text"] = Str })),
                ["sfx"] = Arr(Obj(new() { ["kind"] = new { type = "string", @enum = new[] { "womp", "riser_to", "boom" } }, ["time"] = Num })),
                ["replace_gameplay"] = Obj(new() { ["use"] = new { type = "boolean" }, ["before"] = Num, ["broll_start"] = Num }),
                ["caption_skip"] = Arr(Range),
                ["caption_fix"] = Arr(Obj(new() { ["from"] = Str, ["to"] = Str })),
                ["hashtags"] = Arr(Str),
                ["unused"] = Arr(Str),
            })),
        }),
    };

    internal const string Rules = """
        Du schneidest aus einem Rohvideo von ULEI (Streamer "Uleimon") ein TikTok-Story-Reel. Format: 1080x1920, oben Facecam (ULEI),
        in der Mitte ULEIs eigenes ULEIMON-Overlay, unten Gameplay. Ton: ICH = ULEIs Mikro, VC = Voice-Chat (Freunde).

        Story:
        - Finde den stärksten Bogen: Aufbau -> Eskalation -> Pointe -> kurze Reaktion. Cold Open: sofort rein, kein Anlauf.
        - Nach dem Entfernen aller Pausen soll die Story 18-35 s lang sein (höchstens 50 s). Wähle "ranges" (Quellzeiten in Sekunden)
          etwas großzügiger; nur lange Stille schneidet UClip selbst raus. WENIGE Schnitte: am liebsten EIN zusammenhängender Bereich,
          höchstens 3 Bereiche, kein Hin- und Herspringen. Die Pointe liegt im letzten Drittel (letzte 30 %).
        - Lange Lacher kürzen (nur der Anfang der Reaktion bleibt). Schnitte immer an Wortgrenzen.
        - Höchstens 2 Reels, und ein zweites nur, wenn es eine zweite, unabhängige Story gibt. Keine Story = reels leer und skip_reason füllen.

        Hook (oben eingeblendet, die ersten Sekunden): höchstens etwa 8 Wörter, neugierig machend, NICHT der Titel.
        Genau EIN Teil mit color "green" (das Schlüsselwort), alles andere "white". Genau ein Emoji:
        😭 Fail, 🫣 Horror/Schreck, 🤡 Blamage/Ragebait, 🔥 Skill. 💀 nur, wenn wirklich nichts anderes passt.

        Effekte (alle Zeiten = Quellzeit in Sekunden):
        - big: 2-3 Facecam-Vollbild-Punch-ins, je 0,5-3 s, nur auf echte Reaktionen (Gesicht im Facecam-Bogen ansehen). shake=true nur bei Schreck oder lautem Lachen.
        - slow_zoom: 0-2, auf die Frage/den Aufbau direkt vor der Pointe.
        - pointe: 1-2 Wörter, die groß und grün genau auf dem Wort erscheinen (time = Start des Worts).
        - sfx: immer leer lassen (keine Soundeffekte).
        - replace_gameplay: use=true, wenn das Gameplay im Aufbau langweilig/statisch ist; dann wird Gameplay vor "before" durch Bilder ab "broll_start" aus demselben Video ersetzt. Sonst use=false, before=0, broll_start=0.

        Untertitel: caption_skip für Stellen, wo alle durcheinanderreden oder das Transkript Unsinn erfindet.
        caption_fix für Verhörer (from = falsches Wort klein, to = richtig). Der Name ist immer ULEI (nicht Uli/Ula/Ulay/Ulai).
        Beleidigungen bleiben drin, unzensiert.

        title: kurzer deutscher Titel (für Dateiname und Upload-Text). hashtags: 3-6 passende, ohne #.
        unused: gute Momente, die nicht ins Reel kamen (Quellzeit + kurz was passiert).
        story: 1-2 Sätze, worum es geht.
        """;

    /// <summary>The transcript as lines "[12.3-15.8] ICH: text", a new line at a speaker change or a gap.</summary>
    public static string TranscriptLines(IReadOnlyList<ReelWord> words)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var line = new List<ReelWord>();
        void Flush()
        {
            if (line.Count > 0)
            {
                sb.AppendLine(ci, $"[{line[0].Start:0.0}-{line[^1].End:0.0}] {(line[0].Speaker == Speaker.Ich ? "ICH" : "VC")}: {string.Join(' ', line.Select(w => $"{w.Text}"))}");
                line.Clear();
            }
        }

        foreach (var w in words.OrderBy(w => w.Start))
        {
            if (line.Count > 0 && (line[^1].Speaker != w.Speaker || w.Start - line[^1].End > 0.8 || line.Count >= 14))
            {
                Flush();
            }

            line.Add(w);
        }

        Flush();
        return sb.ToString();
    }

    public async Task<StoryAnswer> PlanAsync(string videoName, double duration, IReadOnlyList<ReelWord> words, IReadOnlyList<ContactSheet> sheets, CancellationToken ct = default)
    {
        var ci = CultureInfo.InvariantCulture;
        AnthropicClient client = new();
        var blocks = new List<BetaContentBlockParam>
        {
            new BetaTextBlockParam { Text = Rules },
            new BetaTextBlockParam
            {
                Text = string.Create(ci, $"Video: {videoName}, Länge {duration:0.0} s.\nTranskript mit Wortzeiten (Sekunden):\n{(words.Count == 0 ? "(kein Text erkannt)" : TranscriptLines(words))}"),
            },
        };
        foreach (var s in sheets.Where(s => File.Exists(s.File)))
        {
            blocks.Add(new BetaTextBlockParam
            {
                Text = string.Create(ci, $"Kontaktbogen {s.What}: {s.Columns} Bilder pro Reihe, von links nach rechts und oben nach unten; Bild k zeigt Sekunde {s.First:0.#} + k*{s.Every:0.#}."),
            });
            blocks.Add(new BetaImageBlockParam
            {
                Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(await File.ReadAllBytesAsync(s.File, ct).ConfigureAwait(false)), MediaType = "image/jpeg" },
            });
        }

        blocks.Add(new BetaTextBlockParam { Text = "Plane jetzt das Reel (oder die zwei Reels) als JSON nach dem Schema." });

        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 8000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            OutputConfig = new BetaOutputConfig { Effort = "medium", Format = new BetaJsonOutputFormat { Schema = Schema } },
            Messages = [new BetaUserMessageParam { Content = blocks }],
        }, ct).ConfigureAwait(false);

        if (response.StopReason == "refusal")
        {
            throw new InvalidOperationException("Claude hat die Anfrage abgelehnt.");
        }

        if (response.StopReason == "max_tokens")
        {
            throw new InvalidOperationException("Claudes Antwort war zu lang und wurde abgeschnitten.");
        }

        return StoryPlanJson.Parse(string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text)), duration);
    }
}
