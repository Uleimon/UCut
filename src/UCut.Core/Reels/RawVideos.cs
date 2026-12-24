using System.Text.Json;
using System.Text.Json.Nodes;

namespace UCut.Reels;

/// <summary>One line of verarbeitet.json.</summary>
public sealed record ProcessedEntry(string Status, string Date, string? Reel, string? Storyboard, string? Config, string? Reason)
{
    /// <summary>How often UClip tried this video ("versuche"); a "fehler" is tried again up to <see cref="RawVideos.MaxAttempts"/> times.</summary>
    public int Attempts { get; init; } = 1;

    public bool Done => Status != "fehler" || Attempts >= RawVideos.MaxAttempts;
}

/// <summary>
/// The raw video folder as Ulei's instructions describe it: oldest first, nothing touched in "Rohvideo",
/// files changed in the last 5 minutes wait, "_Werkzeug\auto.lock" against two runs at once and
/// "_Werkzeug\verarbeitet.json" with what happened to each file.
/// </summary>
public static class RawVideos
{
    public const int MaxAttempts = 3;

    public static readonly TimeSpan StillWriting = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LockValid = TimeSpan.FromHours(3);
    private static readonly string[] VideoTypes = [".mp4", ".mkv", ".mov"];

    public static string ToolFolder(string outputFolder) => Path.Combine(outputFolder, "_Werkzeug");

    public static string RawFolder(string outputFolder, string? setting) =>
        string.IsNullOrWhiteSpace(setting) ? Path.Combine(outputFolder, "Rohvideo") : setting;

    /// <summary>Videos to do, oldest first: not yet in verarbeitet.json and not changed in the last 5 minutes.</summary>
    public static List<string> Pending(string rawFolder, IReadOnlyDictionary<string, ProcessedEntry> processed, DateTime now)
    {
        if (!Directory.Exists(rawFolder))
        {
            return [];
        }

        return new DirectoryInfo(rawFolder).EnumerateFiles()
            .Where(f => VideoTypes.Contains(f.Extension.ToLowerInvariant()) && !(processed.TryGetValue(f.Name, out var p) && p.Done) && now - f.LastWriteTime >= StillWriting)
            .OrderBy(f => f.LastWriteTime)
            .Select(f => f.FullName)
            .ToList();
    }

    /// <summary>Takes the lock. False when another run holds it (younger than 3 hours); an older lock is stale and removed.</summary>
    public static bool TryLock(string toolFolder, DateTime now)
    {
        Directory.CreateDirectory(toolFolder);
        var path = Path.Combine(toolFolder, "auto.lock");
        if (File.Exists(path))
        {
            if (now - File.GetLastWriteTime(path) < LockValid && !LeftByUClip(path))
            {
                return false;
            }

            File.Delete(path);
        }

        try
        {
            using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var w = new StreamWriter(f);
            w.Write($"UClip Story-Reel {now:yyyy-MM-dd HH:mm:ss} (Prozess {Environment.ProcessId})");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A lock from UClip whose process is gone (UClip closed or crashed during a run): it may be removed at once.</summary>
    internal static bool LeftByUClip(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return false;
        }

        var m = System.Text.RegularExpressions.Regex.Match(text, @"^UClip Story-Reel .*\(Prozess (\d+)\)");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var pid))
        {
            return false;
        }

        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited || !p.ProcessName.Contains("UClip", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.Contains("UCut", StringComparison.OrdinalIgnoreCase) && !p.ProcessName.Contains("testhost", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return true; // no such process
        }
    }

    /// <summary>What the lock says and how old it is, for the question "trotzdem starten?".</summary>
    public static string LockText(string toolFolder, DateTime now)
    {
        var path = Path.Combine(toolFolder, "auto.lock");
        if (!File.Exists(path))
        {
            return "";
        }

        var age = now - File.GetLastWriteTime(path);
        string text;
        try
        {
            text = File.ReadAllText(path).Trim();
        }
        catch (IOException)
        {
            text = "";
        }

        return $"Die Sperre {path} ist {(int)age.TotalMinutes} Minuten alt{(text.Length > 0 ? $" ({(text.Length > 120 ? text[..120] : text)})" : "")}.";
    }

    public static void Unlock(string toolFolder)
    {
        var path = Path.Combine(toolFolder, "auto.lock");
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static ProcessedEntry Entry(JsonObject o) =>
        new(Str(o, "status") ?? "", Str(o, "datum") ?? "", Str(o, "reel"), Str(o, "storyboard"), Str(o, "config"), Str(o, "grund"))
        {
            Attempts = o["versuche"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 1,
        };

    /// <summary>Reads verarbeitet.json, either as {"datei.mp4": {...}} or as a list [{"datei": "...", ...}].</summary>
    public static Dictionary<string, ProcessedEntry> Load(string toolFolder)
    {
        var path = Path.Combine(toolFolder, "verarbeitet.json");
        var result = new Dictionary<string, ProcessedEntry>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return result;
        }

        var root = JsonNode.Parse(File.ReadAllText(path));
        if (root is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (value is JsonObject e)
                {
                    result[key] = Entry(e);
                }
            }
        }
        else if (root is JsonArray arr)
        {
            foreach (var e in arr.OfType<JsonObject>())
            {
                if ((Str(e, "datei") ?? Str(e, "file") ?? Str(e, "name")) is { Length: > 0 } name)
                {
                    result[Path.GetFileName(name)] = Entry(e);
                }
            }
        }

        return result;
    }

    public static void Save(string toolFolder, IReadOnlyDictionary<string, ProcessedEntry> entries)
    {
        Directory.CreateDirectory(toolFolder);
        var root = new JsonObject();
        foreach (var (name, e) in entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            var o = new JsonObject { ["status"] = e.Status, ["datum"] = e.Date };
            if (e.Attempts > 1)
            {
                o["versuche"] = e.Attempts;
            }

            if (e.Reel is not null)
            {
                o["reel"] = e.Reel;
            }

            if (e.Storyboard is not null)
            {
                o["storyboard"] = e.Storyboard;
            }

            if (e.Config is not null)
            {
                o["config"] = e.Config;
            }

            if (e.Reason is not null)
            {
                o["grund"] = e.Reason;
            }

            root[name] = o;
        }

        var path = Path.Combine(toolFolder, "verarbeitet.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Move(tmp, path, true);
    }

    public static ProcessedEntry ToEntry(RawResult r, DateTime now, ProcessedEntry? before = null)
    {
        var first = r.Reels.Count > 0 ? r.Reels[0] : null;
        var config = first is null ? null : Path.Combine(Path.GetDirectoryName(first.Storyboard)!, Path.GetFileNameWithoutExtension(first.Video) + "_config.json");
        return new ProcessedEntry(r.Status, now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            r.Reels.Count == 0 ? null : string.Join(" | ", r.Reels.Select(x => x.Video)),
            r.Reels.Count == 0 ? r.Note : string.Join(" | ", r.Reels.Select(x => x.Storyboard)),
            config, r.Reason)
        {
            Attempts = before is { Status: "fehler" } ? before.Attempts + 1 : 1,
        };
    }
}
