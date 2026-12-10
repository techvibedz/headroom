using Headroom.Core.Frames;
using Headroom.Core.Gpu;

namespace Headroom.Core.Analysis;

/// <summary>
/// Turns frames + sensor samples into a ranked list of bottleneck verdicts, each with the evidence
/// that produced it and what to do about it. Pure and deterministic — no I/O, no clocks.
/// </summary>
public static class BottleneckAnalyzer
{
    // Thresholds — named so tests and docs reference the same numbers.
    public const int MinSamples = 6;               // 3 s at 2 Hz
    public const double GpuBoundPct = 95;
    public const double ThreadPinnedPct = 90;
    public const double AllCoresBusyPct = 90;
    public const double GpuLoadedPct = 80;
    public const double VramFullFraction = 0.95;
    public const double RamFullFraction = 0.90;
    public const double DiskBusyPct = 90;
    public const double HotGpuC = 87;
    public const double ClockDecayPct = 8;
    public const double StutterWindowMs = 750;
    public const double MinReportedConfidence = 0.25;

    private static readonly int[] CommonCaps = [30, 60, 72, 75, 90, 100, 120, 144, 165, 170, 180, 240, 360];

    public static Diagnosis Analyze(AnalysisInput input)
    {
        var notes = new List<string>();
        var verdicts = new List<Verdict>();
        var samples = input.Samples.OrderBy(s => s.TMs).ToList();
        var frames = input.Frames;
        var stats = FrameStats.Compute(frames.Select(f => f.FtMs).ToList());
        var ctx = input.Context;

        var duration = frames.Count >= 2 ? (frames[^1].TMs - frames[0].TMs) / 1000.0
                     : samples.Count >= 2 ? (samples[^1].TMs - samples[0].TMs) / 1000.0
                     : 0;

        Diagnosis Done(StutterBreakdown? st = null)
        {
            var ranked = verdicts
                .Where(v => v.Confidence >= MinReportedConfidence)
                .OrderByDescending(v => v.Kind == BottleneckKind.Battery) // battery invalidates everything else
                .ThenByDescending(v => v.Confidence)
                .ToList();
            return new Diagnosis(input.ProcessName, stats, samples.Count, duration, ranked, st, notes);
        }

        if (samples.Count < MinSamples)
        {
            notes.Add($"Not enough sensor data ({samples.Count} samples). Need at least {MinSamples} — about 3 seconds.");
            return Done();
        }

        var hasGpu = samples.Count(s => !double.IsNaN(s.GpuPct)) >= samples.Count / 2;
        if (!hasGpu) notes.Add("No NVIDIA GPU data — GPU-side verdicts (GPU-bound, power, thermal, VRAM) are unavailable.");
        if (frames.Count == 0) notes.Add("No frame data — run as administrator for frametimes. Diagnosis is from sensors only, without stutter analysis.");

        var gpuMed = Median(samples.Select(s => s.GpuPct));
        var threadMed = Median(samples.Select(s => s.BusiestThreadPct));
        var cpuMed = Median(samples.Select(s => s.CpuPct));

        // ---- Battery ----------------------------------------------------------------------
        var batteryFrac = Frac(samples, s => s.OnAc == false);
        if (batteryFrac > 0)
        {
            verdicts.Add(new Verdict(BottleneckKind.Battery, batteryFrac >= 0.5 ? 1.0 : 0.7,
                "Running on battery",
                [$"On battery for {batteryFrac:P0} of this capture."],
                ["Plug in. On battery a laptop's CPU and GPU run at a fraction of their power limits, so every other number here is misleading."]));
        }

        // ---- Idle -------------------------------------------------------------------------
        var idle = frames.Count == 0 && cpuMed < 30 && threadMed < 60 && (!hasGpu || gpuMed < 30);
        if (idle)
        {
            notes.Add("The system is mostly idle. Start a game and play for a bit, then diagnose again.");
            return Done();
        }

        // ---- Frame cap --------------------------------------------------------------------
        var capped = false;
        if (stats != null && frames.Count >= 100)
        {
            var ft = frames.Select(f => f.FtMs).ToArray();
            var mean = ft.Average();
            var cv = Math.Sqrt(ft.Average(x => (x - mean) * (x - mean))) / mean;
            var caps = ctx?.DisplayHz is { } hz ? CommonCaps.Append(hz).Distinct() : CommonCaps;
            var cap = caps.Where(c => Math.Abs(stats.AvgFps - c) / c < 0.03).DefaultIfEmpty(0).First();

            if (cap > 0 && cv < 0.15 && (!hasGpu || gpuMed < 92) && threadMed < ThreadPinnedPct)
            {
                capped = true;
                var isDisplay = ctx?.DisplayHz == cap;
                verdicts.Add(new Verdict(BottleneckKind.FrameCap, 0.85,
                    $"Frame rate is capped at ~{cap} fps",
                    [
                        $"Average {stats.AvgFps:F1} fps with very even frametimes (variation {cv:P0}).",
                        hasGpu ? $"GPU median load only {gpuMed:F0}% and busiest CPU thread {threadMed:F0}% — neither is the limit." : $"Busiest CPU thread {threadMed:F0}% — not the limit.",
                    ],
                    isDisplay
                        ? [$"The cap matches your {cap} Hz display (V-Sync, G-Sync limiter or Reflex). That's usually what you want: going above it adds heat and tearing, not visible smoothness.",
                           "You have headroom — you could raise graphics quality without losing frames."]
                        : ["Something is limiting the frame rate: in-game frame limiter, V-Sync, NVIDIA Control Panel \"Max Frame Rate\", or Battery Boost.",
                           $"If you want more than {cap} fps, raise or remove that limit. Otherwise you have headroom to raise quality."]));
            }
        }

        // ---- GPU-bound --------------------------------------------------------------------
        double gpuConf = 0;
        if (hasGpu)
        {
            var gpuHighFrac = Frac(samples, s => s.GpuPct >= GpuBoundPct);
            gpuConf = Math.Min(1, gpuHighFrac + (gpuMed >= 97 ? 0.1 : 0));
            if (gpuConf >= MinReportedConfidence && !capped)
            {
                verdicts.Add(new Verdict(BottleneckKind.Gpu, gpuConf, "GPU-bound — the graphics card is the limit",
                    [
                        $"GPU load ≥{GpuBoundPct:F0}% in {gpuHighFrac:P0} of samples (median {gpuMed:F0}%).",
                        $"Busiest CPU thread median {threadMed:F0}% — the CPU is keeping up.",
                    ],
                    [
                        "Turn on DLSS (Quality or Balanced). It renders at a lower internal resolution and upscales — the biggest single gain on an RTX GPU.",
                        "Lower the expensive settings first: ray tracing, shadows, volumetric fog/clouds, ambient occlusion. They cost the most for the least visible difference.",
                        "DLSS Frame Generation (RTX 40-series and newer) raises displayed FPS further, at a small latency cost.",
                        "CPU upgrades or CPU tweaks won't help this game in this scene.",
                    ]));
            }
        }

        // ---- CPU-bound --------------------------------------------------------------------
        var gpuWaiting = !hasGpu ? 0.6 : gpuMed < GpuLoadedPct ? 1.0 : gpuMed < 92 ? 0.5 : 0.1;
        var threadFrac = Frac(samples, s => s.BusiestThreadPct >= ThreadPinnedPct);
        var allFrac = Frac(samples, s => s.CpuPct >= AllCoresBusyPct);
        if (!capped && Math.Max(threadFrac, allFrac) * gpuWaiting >= MinReportedConfidence)
        {
            var allCores = allFrac >= threadFrac * 0.6;
            var conf = (allCores ? allFrac : threadFrac) * gpuWaiting;
            var evidence = new List<string>
            {
                allCores
                    ? $"Total CPU load ≥{AllCoresBusyPct:F0}% in {allFrac:P0} of samples (median {cpuMed:F0}%)."
                    : $"One CPU thread ≥{ThreadPinnedPct:F0}% busy in {threadFrac:P0} of samples while total CPU is only {cpuMed:F0}% — the game's main thread is the limit.",
                hasGpu ? $"GPU median load only {gpuMed:F0}% — it's waiting on the CPU." : "No GPU data to confirm the GPU is waiting.",
            };
            var actions = new List<string>
            {
                "Lower CPU-heavy settings: crowd/NPC density, view/draw distance, physics, simulation and shadow-casting light counts.",
                "Raising resolution or graphics quality is nearly free here — the GPU has headroom.",
                "Close background apps (browser tabs, launchers, overlays, RGB software).",
            };
            if (ctx?.SingleChannelRam == true)
            {
                evidence.Add("Single-channel RAM detected — CPU-bound games are where halved memory bandwidth hurts most.");
                actions.Insert(0, "Add a matching second RAM module for dual-channel. In CPU-bound games this is often the largest gain available (10–30%).");
            }
            if (ctx?.IsLaptop == true)
                actions.Add("Use your laptop vendor's performance/turbo mode — laptop CPUs are power-limited and boost higher with it.");

            verdicts.Add(new Verdict(allCores ? BottleneckKind.CpuAllCores : BottleneckKind.CpuSingleThread, conf,
                allCores ? "CPU-bound — all cores are busy" : "CPU-bound — one game thread is the limit",
                evidence, actions));
        }

        // ---- GPU power & thermal (only meaningful under load) ------------------------------
        var loaded = samples.Where(s => s.GpuPct >= GpuLoadedPct).ToList();
        if (hasGpu && loaded.Count >= 4)
        {
            var powerFrac = Frac(loaded, s => (s.GpuLimitBits & GpuLimitReasons.SwPowerCap) != 0
                                              || s.GpuPowerLimitW > 0 && s.GpuPowerW >= s.GpuPowerLimitW * 0.95);
            var weight = Math.Max(gpuConf, 0.5);
            if (powerFrac >= 0.4 && powerFrac * weight >= MinReportedConfidence)
            {
                var avgW = loaded.Average(s => s.GpuPowerW);
                var limitW = Median(loaded.Select(s => s.GpuPowerLimitW));
                var laptop = ctx?.IsLaptop == true;
                verdicts.Add(new Verdict(BottleneckKind.GpuPowerLimit, powerFrac * weight,
                    laptop ? "GPU is at its power limit (normal for laptops)" : "GPU is at its power limit",
                    [$"At the {limitW:F0} W limit in {powerFrac:P0} of loaded samples (average draw {avgW:F0} W)."],
                    laptop
                        ? ["Switch your laptop vendor's app to its performance/turbo mode — it usually raises the GPU power limit (TGP). This is the biggest lever on a laptop.",
                           "Use the original full-wattage charger; weaker chargers lower the limit.",
                           "Undervolting gets more clock per watt — guided in a later phase."]
                        : ["Raise the power limit in your GPU vendor's tool if the card allows it.",
                           "Undervolting gets more clock per watt — guided in a later phase."]));
            }

            var thermFrac = Frac(loaded, s => (s.GpuLimitBits & (GpuLimitReasons.SwThermal | GpuLimitReasons.HwThermal)) != 0);
            var maxTemp = loaded.Max(s => s.GpuTempC);
            var third = loaded.Count / 3;
            var decay = 0.0;
            if (third >= 2)
            {
                var early = Median(loaded.Take(third).Select(s => s.GpuCoreMhz));
                var late = Median(loaded.Skip(loaded.Count - third).Select(s => s.GpuCoreMhz));
                if (early > 0) decay = (early - late) / early * 100;
            }
            var thermConf = Math.Max(thermFrac, Math.Max(maxTemp >= HotGpuC ? 0.7 : 0, decay >= ClockDecayPct ? 0.6 : 0));
            if (thermConf >= MinReportedConfidence)
            {
                var ev = new List<string>();
                if (thermFrac > 0) ev.Add($"Driver reported a thermal clock limit in {thermFrac:P0} of loaded samples.");
                ev.Add($"Peak GPU temperature {maxTemp:F0} °C.");
                if (decay >= ClockDecayPct) ev.Add($"GPU clock fell {decay:F0}% from the start to the end of the capture — classic heat soak.");
                verdicts.Add(new Verdict(BottleneckKind.GpuThermal, thermConf, "GPU is thermal-throttling", ev,
                [
                    ctx?.IsLaptop == true ? "Raise the back of the laptop or use a cooling pad — bottom intakes starve on a flat desk." : "Check case airflow: intake and exhaust fans, dust filters.",
                    "Clean the fans and vents; dust is the most common cause.",
                    "Set the vendor fan mode to max/turbo while gaming.",
                    ctx?.DisplayHz is { } hz ? $"Cap FPS around {hz} (your display's refresh rate) — less heat, steadier clocks." : "Cap FPS near your display's refresh rate — less heat, steadier clocks.",
                ]));
            }
        }

        // ---- Stutter correlation ----------------------------------------------------------
        StutterBreakdown? breakdown = null;
        if (stats != null && frames.Count >= 50)
        {
            var threshold = FrameStats.StutterFactor * stats.MedianMs;
            var stutters = frames.Where(f => f.FtMs > threshold).ToList();
            int disk = 0, vram = 0, cpu = 0, unexplained = 0;
            foreach (var st in stutters)
            {
                var near = Nearest(samples, st.TMs, StutterWindowMs);
                var d = near?.DiskBusyPct >= DiskBusyPct;
                var v = near?.VramFraction >= VramFullFraction;
                var c = near?.BusiestThreadPct >= 95 || near?.CpuPct >= 95;
                if (d) disk++;
                if (v) vram++;
                if (c) cpu++;
                if (!d && !v && !c) unexplained++;
            }
            breakdown = new StutterBreakdown(stutters.Count, disk, vram, cpu, unexplained);

            if (stutters.Count >= 5)
            {
                var diskFrac = disk / (double)stutters.Count;
                if (diskFrac >= 0.4)
                {
                    verdicts.Add(new Verdict(BottleneckKind.Disk, Math.Min(0.95, diskFrac),
                        "Stutters line up with disk activity",
                        [$"{disk} of {stutters.Count} stutters happened while the disk was ≥{DiskBusyPct:F0}% busy."],
                        [
                            "The game is streaming assets. Make sure it's installed on your fastest SSD.",
                            "Pause background downloads and updates (Steam, Windows Update, cloud sync) while playing.",
                            "If it only happens the first time through an area, it's shader/asset caching and will fade.",
                        ]));
                }
                if (unexplained / (double)stutters.Count >= 0.6)
                {
                    notes.Add($"{unexplained} of {stutters.Count} stutters didn't coincide with disk, VRAM or CPU pressure. " +
                              "Common causes: shader compilation (often fades on a second run through the same area), the game engine itself, or background interrupts.");
                }
            }
        }

        // ---- VRAM -------------------------------------------------------------------------
        if (hasGpu)
        {
            var vramFrac = Frac(samples, s => s.VramFraction >= VramFullFraction);
            var corr = breakdown is { Total: >= 5 } b ? b.NearVramFull / (double)b.Total : 0;
            var conf = Math.Min(1, vramFrac + corr * 0.3);
            if (vramFrac >= MinReportedConfidence)
            {
                var total = samples.Select(s => s.VramTotalGb).FirstOrDefault(x => !double.IsNaN(x));
                var ev = new List<string> { $"VRAM ≥{VramFullFraction:P0} full in {vramFrac:P0} of samples ({total:F0} GB card)." };
                if (corr > 0) ev.Add($"{breakdown!.NearVramFull} of {breakdown.Total} stutters happened with VRAM full.");
                verdicts.Add(new Verdict(BottleneckKind.Vram, conf, "Video memory (VRAM) is full", ev,
                [
                    "Lower texture quality one step — it's the biggest VRAM saver and often barely visible.",
                    "Lower shadow and ray-tracing resolution, or turn off ray tracing.",
                    "Close other GPU-using apps (browser, Discord, video players) while gaming.",
                ]));
            }
        }

        // ---- System RAM -------------------------------------------------------------------
        var ramFrac = Frac(samples, s => s.RamFraction >= RamFullFraction);
        if (ramFrac >= MinReportedConfidence)
        {
            var total = samples.Select(s => s.RamTotalGb).FirstOrDefault(x => !double.IsNaN(x));
            verdicts.Add(new Verdict(BottleneckKind.SystemRam, ramFrac, "System memory is nearly full",
                [$"RAM ≥{RamFullFraction:P0} used in {ramFrac:P0} of samples ({total:F0} GB installed)."],
                [
                    "Close browsers, launchers and chat apps before playing — Windows is paging to disk, which causes hitches.",
                    total < 20 ? "Going to 32 GB removes this limit for current games." : "Check for a background app leaking memory (Task Manager → Memory column).",
                ]));
        }

        // ---- Nothing conclusive ------------------------------------------------------------
        var decisive = verdicts.Any(v => v.Confidence >= 0.5 && v.Kind is BottleneckKind.Gpu or BottleneckKind.CpuSingleThread
                                                                     or BottleneckKind.CpuAllCores or BottleneckKind.FrameCap);
        if (!decisive)
        {
            verdicts.Add(new Verdict(BottleneckKind.Undetermined, 0.3, "No single hard bottleneck",
                [
                    hasGpu ? $"GPU median {gpuMed:F0}%, busiest CPU thread median {threadMed:F0}%, total CPU {cpuMed:F0}% — nothing is pinned." : $"Busiest CPU thread median {threadMed:F0}%, total CPU {cpuMed:F0}%.",
                ],
                [
                    "Often one game thread is saturated but Windows moves it between cores, so no single core looks full. Lowering a CPU-heavy setting and checking if FPS rises confirms it.",
                    "Some engines cap themselves internally (common in older and esports titles).",
                    "Record a capture in a heavier scene — busy areas reveal the real limit.",
                ]));
        }

        return Done(breakdown);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static double Frac(IReadOnlyCollection<SamplePoint> xs, Func<SamplePoint, bool> pred)
        => xs.Count == 0 ? 0 : xs.Count(pred) / (double)xs.Count;

    internal static double Median(IEnumerable<double> values)
    {
        var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
        return v.Length == 0 ? double.NaN : FrameStats.Percentile(v, 50);
    }

    /// <summary>Nearest sample to <paramref name="t"/> within <paramref name="window"/> ms. Samples must be sorted by time.</summary>
    internal static SamplePoint? Nearest(List<SamplePoint> sorted, double t, double window)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sorted[mid].TMs < t) lo = mid + 1; else hi = mid;
        }
        SamplePoint? best = null;
        var bestDist = double.MaxValue;
        for (var i = Math.Max(0, lo - 1); i <= Math.Min(sorted.Count - 1, lo); i++)
        {
            var d = Math.Abs(sorted[i].TMs - t);
            if (d < bestDist) { bestDist = d; best = sorted[i]; }
        }
        return bestDist <= window ? best : null;
    }
}
