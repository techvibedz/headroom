using System.Globalization;
using System.Text.Json;
using Headroom.Core.Frames;
using Headroom.Core.Gpu;

namespace Headroom.Core.Analysis;

public sealed record CaptureInfo(string Directory, string ProcessName, DateTime Started)
{
    public string Label => $"{Started:yyyy-MM-dd HH:mm:ss} · {ProcessName}";
}

/// <summary>Reads captures written by <see cref="CaptureRecorder"/> (including Phase 1 captures, which lack some columns).</summary>
public static class CaptureStore
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep "—", "≥", "°C" readable
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static IReadOnlyList<CaptureInfo> List(string root)
    {
        if (!System.IO.Directory.Exists(root)) return [];
        return new DirectoryInfo(root).GetDirectories()
            .Where(d => File.Exists(Path.Combine(d.FullName, "frames.csv")) && File.Exists(Path.Combine(d.FullName, "sensors.csv")))
            .Select(d =>
            {
                var name = d.Name.Contains('_') ? d.Name[(d.Name.IndexOf('_') + 1)..] : d.Name;
                return new CaptureInfo(d.FullName, name, d.CreationTime);
            })
            .OrderByDescending(c => c.Started)
            .ToList();
    }

    public static AnalysisInput Load(string dir)
    {
        var frames = ReadCsv(Path.Combine(dir, "frames.csv"))
            .Select(r => new FramePoint(r.D("t_ms"), r.D("frametime_ms")))
            .Where(f => !double.IsNaN(f.FtMs))
            .ToList();

        var samples = ReadCsv(Path.Combine(dir, "sensors.csv"))
            .Select(r => new SamplePoint(
                r.D("t_ms"), r.D("cpu_pct"), r.D("busiest_thread_pct"), r.D("ram_used_gb"), r.D("ram_total_gb"),
                r.D("gpu_pct"), r.D("gpu_temp_c"), r.D("gpu_power_w"), r.D("gpu_power_limit_w"), r.D("gpu_core_mhz"),
                r.D("vram_used_gb"), r.D("vram_total_gb"),
                r.U("gpu_limit_bits") ?? BitsFromText(r.S("gpu_limiters")),
                r.D("disk_busy_pct"),
                bool.TryParse(r.S("on_ac"), out var ac) ? ac : null))
            .ToList();

        string name = Path.GetFileName(dir);
        name = name.Contains('_') ? name[(name.IndexOf('_') + 1)..] : name;
        var summaryPath = Path.Combine(dir, "summary.json");
        if (File.Exists(summaryPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
                if (doc.RootElement.TryGetProperty("ProcessName", out var p) && p.GetString() is { Length: > 0 } n) name = n;
            }
            catch (JsonException) { }
        }

        SystemContext? ctx = null;
        var ctxPath = Path.Combine(dir, "context.json");
        if (File.Exists(ctxPath))
        {
            try { ctx = JsonSerializer.Deserialize<SystemContext>(File.ReadAllText(ctxPath), Json); }
            catch (JsonException) { }
        }

        return new AnalysisInput(name, frames, samples, ctx);
    }

    /// <summary>Phase 1 captures stored decoded limiter names instead of the raw bitmask.</summary>
    private static ulong BitsFromText(string text)
    {
        ulong bits = 0;
        if (text.Contains("Power limit")) bits |= GpuLimitReasons.SwPowerCap;
        if (text.Contains("Thermal")) bits |= GpuLimitReasons.SwThermal;
        if (text.Contains("Power brake")) bits |= GpuLimitReasons.HwPowerBrake;
        return bits;
    }

    private sealed class Row(Dictionary<string, int> cols, string[] cells)
    {
        public string S(string col) => cols.TryGetValue(col, out var i) && i < cells.Length ? cells[i].Trim().Trim('"') : "";

        public double D(string col)
            => double.TryParse(S(col), NumberStyles.Float, Inv, out var v) ? v : double.NaN;

        public ulong? U(string col)
            => cols.ContainsKey(col) && ulong.TryParse(S(col), NumberStyles.Integer, Inv, out var v) ? v : null;
    }

    private static IEnumerable<Row> ReadCsv(string path)
    {
        using var reader = new StreamReader(path);
        var header = reader.ReadLine();
        if (header == null) yield break;
        var cols = header.Split(',').Select((h, i) => (h.Trim(), i)).ToDictionary(x => x.Item1, x => x.i);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            yield return new Row(cols, SplitCsv(line));
        }
    }

    private static string[] SplitCsv(string line)
    {
        var cells = new List<string>();
        var sb = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') quoted = !quoted;
            else if (c == ',' && !quoted) { cells.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        cells.Add(sb.ToString());
        return cells.ToArray();
    }
}
