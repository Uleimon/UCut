using System.Diagnostics;
using System.Text;
using System.Text.Json;
using UCut.Media;

namespace UCut.Analysis;

/// <summary>
/// Claude Code on Ulei's PC ("claude" command, signed in with the Claude subscription): UClip asks it instead of the paid API.
/// It may only read files in its own temporary folder (Read tool), nothing else.
/// </summary>
public static class ClaudeCode
{
    /// <summary>The claude command, or null when Claude Code is not installed.</summary>
    public static string? Find()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : ["claude"];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(home, ".local", "bin"));
        dirs.Add(Path.Combine(home, ".claude", "local"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var dir in dirs)
        {
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
                catch (ArgumentException)
                {
                    // odd PATH entry
                }
            }
        }

        return null;
    }

    /// <summary>The JSON object in Claude Code's answer (it sometimes wraps it in ``` or adds a sentence).</summary>
    public static string ExtractJson(string text)
    {
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            throw new InvalidDataException("Claude Code hat keinen Plan geschickt.");
        }

        return text[start..(end + 1)];
    }

    /// <summary>The "result" text of `claude -p --output-format json`; throws when Claude Code reports an error (e.g. limit reached).</summary>
    public static string ResultText(string stdout)
    {
        using var doc = JsonDocument.Parse(stdout.Trim());
        var root = doc.RootElement;
        var result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
        if (root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException("Claude Code: " + (result.Length > 0 ? result : "Fehler"));
        }

        return result;
    }

    /// <summary>Asks Claude Code in <paramref name="cwd"/> and returns its answer text. Throws when it is not signed in, the limit is reached or it takes too long.</summary>
    public static async Task<string> AskAsync(string executable, string cwd, string prompt, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        int code;
        string stdout, stderr;
        try
        {
            (code, stdout, stderr) = await RunAsync(executable, cwd, prompt, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Claude Code hat nach {timeout.TotalMinutes:0} Minuten nicht geantwortet.");
        }

        if (code != 0 && stdout.Trim().Length == 0)
        {
            var tail = stderr.Trim();
            throw new InvalidOperationException($"Claude Code ist mit Code {code} beendet: {(tail.Length > 300 ? tail[..300] : tail)}");
        }

        return ResultText(stdout);
    }

    private static async Task<(int Code, string StdOut, string StdErr)> RunAsync(string executable, string cwd, string prompt, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-p", "--output-format", "json", "--max-turns", "20", "--allowedTools", "Read" })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            Gentle.Lower(process);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Claude Code konnte nicht gestartet werden.", ex);
        }

        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}
