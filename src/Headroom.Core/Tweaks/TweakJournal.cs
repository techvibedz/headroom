using System.Text.Json;
using System.Text.Json.Serialization;

namespace Headroom.Core.Tweaks;

public enum JournalOp
{
    /// <summary>Written BEFORE the change, with the prior state. Counts as active until a Failed/Reverted entry refers to it.</summary>
    Apply,
    /// <summary>The apply did not take effect and was rolled back.</summary>
    Failed,
    /// <summary>The user reverted a previous apply.</summary>
    Reverted,
}

public sealed record JournalEntry(
    Guid Id,
    DateTime AtUtc,
    JournalOp Op,
    string TweakId,
    string? Target,
    string Title,
    Snapshot? Before = null,
    Guid? RefersTo = null,
    string? Detail = null,
    string? Source = null)
{
    [JsonIgnore] public string Key => Target is null ? TweakId : $"{TweakId}|{Target}";
}

/// <summary>A change Headroom made that is still in effect and can be reverted.</summary>
/// <param name="Source">Who applied it: null = the user; "profile:&lt;game&gt;" = a game profile (auto-reverted when no profile needs it).</param>
public sealed record ActiveTweak(Guid ApplyId, DateTime AppliedUtc, string TweakId, string? Target, string Title, Snapshot Before, string? Source = null)
{
    public string Key => Target is null ? TweakId : $"{TweakId}|{Target}";
}

/// <summary>
/// Append-only JSON-lines log of every change, written before the change happens (write-ahead).
/// If Headroom crashes mid-apply the entry is still there, so the change can still be reverted.
/// Human-readable on purpose: you can open the file and see exactly what was done.
/// </summary>
public sealed class TweakJournal(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();

    public string Path { get; } = path;

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Headroom", "tweak-journal.jsonl");

    public void Append(JournalEntry e)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            using var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var w = new StreamWriter(fs);
            w.WriteLine(JsonSerializer.Serialize(e, Json));
            w.Flush();
            fs.Flush(flushToDisk: true); // durable before the change is made
        }
    }

    public IReadOnlyList<JournalEntry> ReadAll()
    {
        lock (_gate)
        {
            if (!File.Exists(Path)) return [];
            var list = new List<JournalEntry>();
            foreach (var line in File.ReadLines(Path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<JournalEntry>(line, Json) is { } e) list.Add(e); }
                catch (JsonException) { /* a torn final line from a crash; everything before it is intact */ }
            }
            return list;
        }
    }

    public IReadOnlyList<ActiveTweak> Active()
    {
        var all = ReadAll();
        var closed = all.Where(e => e.Op is JournalOp.Failed or JournalOp.Reverted && e.RefersTo is not null)
                        .Select(e => e.RefersTo!.Value)
                        .ToHashSet();
        return all.Where(e => e.Op == JournalOp.Apply && e.Before is not null && !closed.Contains(e.Id))
                  .Select(e => new ActiveTweak(e.Id, e.AtUtc, e.TweakId, e.Target, e.Title, e.Before!, e.Source))
                  .ToList();
    }
}
