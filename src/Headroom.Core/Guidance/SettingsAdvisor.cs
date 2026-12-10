using Headroom.Core.Analysis;

namespace Headroom.Core.Guidance;

/// <summary>
/// One in-game setting to try. <see cref="TestLabel"/> is what the benchmark records as the "B" change,
/// so every suggestion can be proven (or disproven) with an A/B run instead of taken on faith.
/// </summary>
public sealed record SettingAdvice(int Rank, string Setting, string Change, string Why, string ExpectedGain, string TestLabel);

public sealed record AdvicePlan(BottleneckKind? Bottleneck, string Headline, string Summary, IReadOnlyList<SettingAdvice> Steps);

/// <summary>
/// Maps a measured bottleneck to in-game settings, ordered by "most FPS for least visual cost".
/// Pure function: the ranking is the product; the benchmark is the judge.
/// </summary>
public static class SettingsAdvisor
{
    public static AdvicePlan For(Diagnosis? diagnosis, SystemContext? ctx = null)
    {
        var kind = diagnosis?.Primary?.Kind;
        var game = diagnosis?.ProcessName;
        var forGame = game is null ? "" : $" for {game}";
        var laptop = ctx?.IsLaptop == true;

        return kind switch
        {
            BottleneckKind.Gpu or BottleneckKind.GpuPowerLimit or BottleneckKind.GpuThermal => Gpu(kind.Value, forGame, laptop),
            BottleneckKind.Vram => Vram(forGame),
            BottleneckKind.CpuSingleThread or BottleneckKind.CpuAllCores => Cpu(kind.Value, forGame, ctx),
            BottleneckKind.SystemRam => Ram(forGame, ctx),
            BottleneckKind.Disk => Disk(forGame),
            BottleneckKind.FrameCap => Cap(forGame, ctx),
            BottleneckKind.Battery => new(kind, "Plug in first",
                "The capture ran on battery. Every other number is meaningless until you're on AC power — re-capture plugged in.", []),
            _ => new(kind, diagnosis is null ? "Diagnose a game first" : "No clear bottleneck",
                diagnosis is null
                    ? "Run a capture on the Frames tab, then open it on Diagnose. Advice here is ranked from what that capture measured."
                    : "The capture didn't point at one limit. Try a longer capture in a demanding scene; meanwhile the general list below is safe to test.",
                General()),
        };
    }

    private static AdvicePlan Gpu(BottleneckKind kind, string forGame, bool laptop)
    {
        var steps = new List<(string, string, string, string)>
        {
            ("Upscaling (DLSS / FSR / XeSS)", "Turn on, Quality preset",
             "Renders at a lower internal resolution and reconstructs. The single biggest lever when the GPU is the limit.",
             "+25–50% FPS"),
            ("Shadows", "Ultra → Medium",
             "Shadow maps are rendered several times per frame; above Medium the visual difference is small.",
             "+5–15%"),
            ("Volumetric fog / clouds / lighting", "Lower one step",
             "Ray-marched effects scale with resolution and are often the most expensive single setting.",
             "+5–15%"),
            ("Ray tracing", "Off, or lowest preset",
             "RT commonly costs 30–60% on mid-range GPUs; keep it only if you've measured it's affordable.",
             "+30–60% if it was on"),
            ("Screen-space reflections / ambient occlusion", "High → Medium",
             "Full-screen passes whose cost scales with pixel count.",
             "+3–8%"),
            ("Frame Generation (DLSS 3 / FSR 3)", "On, only if base FPS ≥ 50",
             "Doubles displayed frames but adds latency; don't use it to rescue a low base frame rate in competitive games.",
             "~1.6–1.9× displayed FPS"),
        };
        var headline = kind switch
        {
            BottleneckKind.GpuPowerLimit => "GPU is power-limited — reduce GPU work",
            BottleneckKind.GpuThermal => "GPU is thermal-limited — reduce GPU work and fix cooling",
            _ => "GPU-bound — reduce GPU work",
        };
        var summary = "The GPU is the limit" + forGame + ", so settings that cut pixels and per-pixel work pay off; CPU-side settings won't." +
                      (kind == BottleneckKind.GpuThermal ? " Also see the Hardware guide below: cooling is part of this fix." : "") +
                      (laptop && kind == BottleneckKind.GpuPowerLimit ? " On a laptop, the vendor's performance profile raises the power limit — see the Hardware guide." : "");
        return Plan(kind, headline, summary, steps);
    }

    private static AdvicePlan Vram(string forGame) => Plan(BottleneckKind.Vram, "VRAM is full — cut memory, not compute",
        "Video memory ran out" + forGame + ". When it overflows the GPU pulls textures over PCIe, which shows up as stutter rather than lower average FPS.",
        [
            ("Texture quality", "One step down (e.g. Ultra → High)", "Textures are most of VRAM. One step usually frees 1–2 GB with little visible change at 1080p–1200p.", "Fewer stutters; 0.1% low up"),
            ("Ray tracing", "Off", "BVH structures and RT buffers take 0.5–1.5 GB.", "Large VRAM saving"),
            ("Upscaling", "On (Quality)", "Lower internal resolution means smaller render targets.", "Some VRAM, plus FPS"),
            ("Frame Generation", "Off", "It keeps extra frame buffers resident.", "~0.3–0.6 GB"),
            ("Background apps", "Close browsers / Discord overlay", "Hardware-accelerated apps hold VRAM too.", "0.2–1 GB"),
        ]);

    private static AdvicePlan Cpu(BottleneckKind kind, string forGame, SystemContext? ctx)
    {
        var steps = new List<(string, string, string, string)>
        {
            ("Crowd / NPC density", "Lower", "Simulation and AI run on the CPU every frame.", "+5–20% in busy scenes"),
            ("View / object draw distance", "One step down", "Fewer objects means fewer draw calls for the CPU to submit.", "+5–15%"),
            ("Physics / destruction detail", "Lower", "CPU-side simulation.", "+3–10%"),
            ("Graphics API", "Try DX12 or Vulkan if offered", "Modern APIs spread draw-call work over more cores.", "0–20%, game-dependent"),
            ("NVIDIA Reflex", "On (or On + Boost)", "Doesn't raise FPS, but removes the render queue so input feels like a higher frame rate.", "Lower latency"),
            ("Resolution / GPU settings", "Can go UP for free", "The GPU has idle headroom; raising GPU-only settings won't cost FPS here.", "Better image at the same FPS"),
        };
        var headline = kind == BottleneckKind.CpuSingleThread ? "One CPU thread is the limit" : "All CPU cores are busy";
        var summary = $"The CPU is the limit{forGame}. Lowering resolution or textures won't help — cut simulation and draw calls instead." +
                      (ctx?.SingleChannelRam == true ? " Your RAM runs single-channel, which hurts CPU-bound games most; see the Hardware guide." : "") +
                      (kind == BottleneckKind.CpuAllCores ? " Close background apps (browsers, launchers, RGB software) before retesting." : "");
        return Plan(kind, headline, summary, steps);
    }

    private static AdvicePlan Ram(string forGame, SystemContext? ctx) => Plan(BottleneckKind.SystemRam, "System RAM is nearly full",
        "Windows was paging" + forGame + ". That causes long hitches no setting fully hides." +
        (ctx?.SingleChannelRam == true ? " A second matching module fixes both capacity and single-channel bandwidth." : ""),
        [
            ("Background apps", "Close browser tabs, launchers you aren't using", "Every GB freed is a GB the game doesn't page.", "Fewer long hitches"),
            ("Texture quality", "One step down", "Some games mirror textures in system RAM.", "0.5–2 GB"),
            ("Game's own memory options", "e.g. streaming budget / 'low memory mode'", "Some engines expose a RAM budget directly.", "Varies"),
        ]);

    private static AdvicePlan Disk(string forGame) => Plan(BottleneckKind.Disk, "Stutters line up with disk reads",
        "Hitches" + forGame + " coincide with storage activity — usually asset streaming or shader compilation.",
        [
            ("Install location", "Move the game to the NVMe SSD", "Streaming from HDD or a slow SATA drive causes traversal stutter.", "Large if it was on HDD"),
            ("Shader pre-compilation", "Let it finish on first launch; don't skip", "Compiling shaders mid-game shows up as disk + CPU spikes.", "Removes first-run stutter"),
            ("Texture streaming pool / quality", "One step down", "Less data to stream per second.", "Fewer hitches"),
            ("DirectStorage", "On, if the game offers it", "Moves decompression to the GPU.", "Faster streaming"),
        ]);

    private static AdvicePlan Cap(string forGame, SystemContext? ctx)
    {
        var hz = ctx?.DisplayHz;
        return Plan(BottleneckKind.FrameCap, "Frame rate is capped",
            $"FPS sits flat at a limit{forGame}. That's not a performance problem — it's a setting." + (hz is { } h ? $" Your display runs at {h} Hz." : ""),
            [
                ("V-Sync", "Off, if you have G-SYNC/FreeSync; otherwise keep it", "V-Sync caps to the refresh rate and adds latency.", "Uncapped FPS"),
                ("In-game FPS limit", hz is { } h2 ? $"Set to {h2 - 3} (just under {h2} Hz)" : "Set just under your refresh rate",
                 "Keeps G-SYNC active and avoids V-Sync latency; stable pacing beats a higher, ragged number.", "Smoother pacing"),
                ("NVIDIA Control Panel → Max Frame Rate", "Check it isn't set lower than intended", "A global cap here overrides the game.", "—"),
                ("Battery Boost / Whisper Mode", "Off while plugged in", "NVIDIA laptop features that cap FPS to save power.", "Removes 30–40 FPS caps"),
            ]);
    }

    private static IReadOnlyList<SettingAdvice> General() => Number(
    [
        ("Upscaling (DLSS / FSR / XeSS)", "Quality preset", "Usually the best FPS-per-visual-cost trade in any game.", "+25–50% if GPU-bound"),
        ("Shadows", "Ultra → Medium", "Large cost, small visual difference.", "+5–15% if GPU-bound"),
        ("NVIDIA Reflex", "On", "Lower latency in any situation.", "Lower latency"),
        ("Frame cap", "Just under refresh rate", "Even frame pacing.", "Smoother"),
    ]);

    private static AdvicePlan Plan(BottleneckKind? kind, string headline, string summary, IEnumerable<(string, string, string, string)> steps)
        => new(kind, headline, summary, Number(steps));

    private static IReadOnlyList<SettingAdvice> Number(IEnumerable<(string Setting, string Change, string Why, string Gain)> steps)
        => steps.Select((s, i) => new SettingAdvice(i + 1, s.Setting, s.Change, s.Why, s.Gain, $"{s.Setting}: {s.Change}")).ToList();
}
