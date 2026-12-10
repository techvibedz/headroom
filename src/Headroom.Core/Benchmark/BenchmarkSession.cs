using System.Text.Json;
using System.Text.Json.Serialization;
using Headroom.Core.Analysis;

namespace Headroom.Core.Benchmark;

public enum Side { Baseline, Change }

public sealed class BenchmarkRun
{
    public int Index { get; set; }
    public Side Side { get; set; }
    public string? CaptureDir { get; set; }
    public double? AvgFps { get; set; }
    public double? OnePercentLowFps { get; set; }

    [JsonIgnore] public bool Done => CaptureDir != null;
    [JsonIgnore] public string Label => $"Run {Index + 1} · {(Side == Side.Baseline ? "baseline" : "with change")}";
}

/// <summary>
/// A planned A/B benchmark, persisted after every run so a restart loses nothing.
/// Runs alternate in an ABBA pattern so slow drift (the laptop heating up over time) hits both sides equally
/// instead of always penalising whichever side runs last.
/// </summary>
public sealed class BenchmarkSession
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ResultJson = new(Json)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, // NaN when a metric is missing
    };

    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string ProcessName { get; set; } = "";
    public string ChangeTitle { get; set; } = "";

    /// <summary>Set when the change is a Headroom tweak, which the benchmark toggles itself between runs.</summary>
    public string? TweakId { get; set; }
    public string? TweakTarget { get; set; }

    public int RunsPerSide { get; set; }
    public int DurationSeconds { get; set; }
    public List<BenchmarkRun> Runs { get; set; } = [];

    [JsonIgnore] public string Directory { get; set; } = "";
    [JsonIgnore] public bool IsTweak => TweakId != null;
    [JsonIgnore] public BenchmarkRun? Next => Runs.FirstOrDefault(r => !r.Done);
    [JsonIgnore] public bool IsComplete => Runs.Count > 0 && Runs.All(r => r.Done);
    [JsonIgnore] public string Label => $"{CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {ProcessName} · {ChangeTitle}" + (IsComplete ? "" : " (unfinished)");

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Headroom", "benchmarks");

    /// <summary>1 → AB · 2 → AB BA · 3 → AB BA AB.</summary>
    public static IReadOnlyList<Side> Schedule(int runsPerSide)
    {
        if (runsPerSide is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(runsPerSide));
        var list = new List<Side>();
        for (var i = 0; i < runsPerSide; i++)
        {
            if (i % 2 == 0) { list.Add(Side.Baseline); list.Add(Side.Change); }
            else { list.Add(Side.Change); list.Add(Side.Baseline); }
        }
        return list;
    }

    public static BenchmarkSession Create(string root, string processName, string changeTitle,
        string? tweakId, string? tweakTarget, int runsPerSide, int durationSeconds, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(processName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        var s = new BenchmarkSession
        {
            Id = $"{now.ToLocalTime():yyyyMMdd-HHmmss}_{safe}",
            CreatedUtc = now,
            ProcessName = processName,
            ChangeTitle = changeTitle,
            TweakId = tweakId,
            TweakTarget = tweakTarget,
            RunsPerSide = runsPerSide,
            DurationSeconds = durationSeconds,
            Runs = Schedule(runsPerSide).Select((side, i) => new BenchmarkRun { Index = i, Side = side }).ToList(),
        };
        s.Directory = Path.Combine(root, s.Id);
        s.Save();
        return s;
    }

    public void Save()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tmp = Path.Combine(Directory, "session.json.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, Path.Combine(Directory, "session.json"), overwrite: true); // atomic replace
    }

    public static BenchmarkSession Load(string dir)
    {
        var s = JsonSerializer.Deserialize<BenchmarkSession>(File.ReadAllText(Path.Combine(dir, "session.json")), Json)
                ?? throw new InvalidDataException("Empty benchmark file.");
        s.Directory = dir;
        return s;
    }

    public static IReadOnlyList<BenchmarkSession> List(string root)
    {
        if (!System.IO.Directory.Exists(root)) return [];
        var list = new List<BenchmarkSession>();
        foreach (var d in System.IO.Directory.GetDirectories(root))
        {
            if (!File.Exists(Path.Combine(d, "session.json"))) continue;
            try { list.Add(Load(d)); } catch (Exception e) when (e is JsonException or InvalidDataException or IOException) { }
        }
        return list.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    /// <summary>Attaches a finished capture to the next pending run.</summary>
    public BenchmarkRun RecordNext(string captureDir, double? avgFps, double? onePercentLow)
    {
        var run = Next ?? throw new InvalidOperationException("All runs are already recorded.");
        run.CaptureDir = captureDir;
        run.AvgFps = avgFps;
        run.OnePercentLowFps = onePercentLow;
        Save();
        return run;
    }

    /// <summary>Loads every recorded run and compares baseline vs change. Writes result.json next to the session.</summary>
    public ComparisonResult Compare()
    {
        static RunData LoadRun(BenchmarkRun r) => RunData.From(r.Label, CaptureStore.Load(r.CaptureDir!));
        var done = Runs.Where(r => r.Done).ToList();
        var result = BenchmarkComparer.Compare(
            done.Where(r => r.Side == Side.Baseline).Select(LoadRun).ToList(),
            done.Where(r => r.Side == Side.Change).Select(LoadRun).ToList());
        File.WriteAllText(Path.Combine(Directory, "result.json"), JsonSerializer.Serialize(result, ResultJson));
        return result;
    }
}
