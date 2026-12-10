<p align="center"><img src="docs/logo.png" width="96" alt="Headroom logo"></p>

<h1 align="center">Headroom</h1>
<p align="center"><b>Game performance lab for Windows.</b><br>Measure what's limiting your games, fix it, and prove the fix worked, with numbers.</p>

<p align="center"><a href="../../releases/latest"><b>⬇ Download Headroom.exe</b></a></p>

---

Built on one rule: **measure → attribute → tune → verify → revert**. No blind tweaks: every change must be measurable and undoable.

## Install

1. Download **Headroom.exe** from the [latest release](../../releases/latest). It's a single self-contained file; no .NET install needed.
2. Put it in a folder you own (e.g. `Documents\Headroom`) so the updater can replace it.
3. Run it. Windows SmartScreen may warn because the exe isn't code-signed: **More info → Run anyway**.
4. For frame capture (FPS, frametimes, benchmarks), use **Relaunch as admin** in the title bar.

Headroom checks GitHub for new releases on startup (you can turn that off in **Settings**). When one is out, **Settings → Install and restart** downloads it, verifies its SHA-256 against the published checksum, swaps the exe and restarts.

## How to use it

| Step | Where | What you do |
|---|---|---|
| 1. One-click optimize | **Optimize** | *Relaunch as admin* (top right), press **Optimize everything**. Applies the Headroom Gaming power plan, laptop Performance mode, NVIDIA driver settings, CPU scheduling and the Windows tweaks below in one go. Restart once if it asks. |
| 2. Leave Game Boost on | **Optimize** | When a game starts it gets High priority; browsers, launchers and sync apps are slowed; Search indexing pauses; cached memory is freed. All undone when the game exits. Turn on tray mode in **Settings** so it works with the window closed. |
| 3. Trim startup apps | **Optimize → Startup apps** | Disable what you don't need starting with Windows (same switch as Task Manager). |
| 4. Find what's left | **Diagnose → Advisor** | Play for a minute, press *Diagnose*: GPU, CPU, VRAM, RAM, disk or frame cap. Advisor ranks in-game settings for that limit. |
| 5. Prove it | **Benchmark** | A/B test one change (ABBA runs, confidence intervals). Keep it only if it's really better. |

## What each page does

Everything is read-only except the **Tweaks** tab, which only changes something when you click *Apply*, and can undo every change it made.

| Page | What it does |
|---|---|
| **Home** | Overview, live "right now" verdict, status of tweaks / profiles / frame capture, and the step-by-step guide. |
| **Optimize** | One-click deep tuning with a live "N of M active" score and **Undo everything**. **Power**: a "Headroom Gaming" power plan (cores never park, aggressive turbo, energy preference = performance, PCIe/USB power saving off) and Windows power mode. **Laptop**: the maker's firmware Performance mode (ASUS today). **CPU**: MMCSS game scheduling, foreground priority boost. **GPU**: NVIDIA global driver settings (prefer maximum performance, low latency, texture filtering performance, threaded optimization) through NVAPI, plus HAGS. **Input**: mouse acceleration off. **Background**: Game DVR capture off, Store apps can't run in the background. **Game Boost**: live per-game priority / EcoQoS / service pause / standby-memory purge / power plan, restored when the game exits and after a crash. **Startup apps**: disable/enable. |
| **Live** | CPU total vs busiest thread, effective CPU clock, RAM, disk, AC/battery, GPU load / temp / power vs limit / clocks / VRAM, and *what is capping GPU clocks right now* (power limit, thermal, …) straight from the NVIDIA driver. |
| **Frames** | Real per-frame timing from Windows' ETW graphics events (the same source PresentMon and CapFrameX use). Average FPS, 1% and 0.1% lows, frametime graph, stutter count. **Record 60 s** saves `frames.csv`, `sensors.csv` and `summary.json` to `Documents\Headroom\captures\`. Needs admin. |
| **Diagnose** | Ranked bottleneck verdicts, each with the evidence behind it and what to do about it: GPU-bound, CPU-bound (one thread vs all cores), GPU power limit, thermal throttling (including clock decay over time), VRAM full, system RAM full, disk-driven stutter, frame-rate cap, battery. Stutters are lined up against sensor readings (±750 ms) to show what each one coincided with. Works live (last 30 s), on any saved capture, and runs automatically when a recording finishes (`diagnosis.json`). The Live tab shows a one-line "right now" verdict. |
| **Benchmark** | Guided A/B test of one change — a Headroom tweak (toggled automatically between runs) or anything you change yourself (DLSS mode, a graphics setting, a driver option). Runs alternate ABBA so warm-up drift cancels out; a 5 s countdown lets you switch back to the game. Result: average FPS, 1% / 0.1% lows and stutters per minute with 95% confidence intervals and a plain verdict (Better / Worse / No real difference / Unclear). For tweaks it then offers *Keep* or *Undo*. Also: reopen or resume previous benchmarks, and quick-compare any two captures. |
| **Advisor** | In-game settings ranked for the bottleneck the last diagnosis found (GPU, VRAM, CPU, RAM, disk, frame cap), each with why it helps and a typical gain. **Test it →** sets up an A/B benchmark for that change. Beside it, a hardware & firmware guide tailored to this PC: the laptop maker's performance profile app, a second RAM module for dual-channel, cooling, GPU undervolting, MUX switch, XMP, Resizable BAR, BIOS updates. Headroom never does those itself. |
| **Tweaks** | Per game: high-performance GPU, always-High CPU priority, fullscreen optimizations off. Also all Safe-tier changes: Windows power mode → Best performance, Optimizations for windowed games, background recording off, Game Mode on, display at its max refresh rate, and per game: run on the high-performance GPU. Each shows its current value, expected impact and status (Recommended / Already set / Applied by Headroom). One-click *Revert* per change, or *Revert everything*. **Game profiles**: pick a game, tick Safe settings, and they apply while it runs and are undone when it exits. **Advanced** (admin + restart): hardware-accelerated GPU scheduling, and MPO off for flicker troubleshooting. A restore point is created first and a banner reminds you to restart. **Background**: keep running in the tray, start with Windows. |
| **System check** | Full inventory plus findings: display below its max refresh rate, laptop on battery, Windows power mode, single-channel or under-clocked RAM, Resizable BAR off, hybrid-graphics routing, HAGS, Game Mode, background recording, HDDs. |

### Design choices
- **No kernel driver.** Sensors come from Windows performance counters and NVML (`nvml.dll`, shipped with the NVIDIA driver). Nothing that Defender flags, nothing that can bluescreen.
- **Runs unelevated by default.** Frame capture needs admin, so the app offers an explicit *Relaunch as admin*.
- **Pure analysis.** `InventoryAnalyzer`, `BottleneckAnalyzer` and `FrameStats` are pure functions with unit tests. Every threshold is a named constant in `BottleneckAnalyzer`.
- **One clock.** Frames use their ETW event timestamp (not arrival time, which can lag ~1 s) on the same monotonic clock as sensor samples, so stutter correlation is accurate.
- **Context-aware.** Laptop vs desktop, single-channel RAM and display refresh rate change the verdicts and advice (e.g. a power-limited laptop GPU is reported as normal, with the vendor performance mode as the fix).

### Known limits
- CPU temperature isn't shown (needs a kernel driver; deferred on purpose).
- GPU sensors are NVIDIA-only. AMD/Intel GPUs show in the inventory but not live.
- Frametimes cover DXGI (DX10/11/12) and D3D9. Pure Vulkan/OpenGL games that don't present through DXGI won't appear.
- Diagnosis without admin rights is sensor-only (no stutter analysis). A game thread that Windows moves between cores can hide a CPU limit; the engine says so rather than guessing.
- On hybrid-graphics laptops, live polling keeps the NVIDIA GPU awake. Use *Pause monitoring* when you're not gaming.

### How tweaks stay safe
- **Tiers.** Safe: current-user settings and the display/power APIs. No admin, no reboot. Advanced: two machine-wide registry values, which need admin and a restart, and get a System Restore point first when Windows allows one. Never: services, drivers, firmware or security settings.
- **Profiles own only what they applied.** Profile changes are tagged in the journal. Each check (every 2 s) undoes profile changes no running game needs. Settings you changed yourself are never touched. After a crash or reboot this recovers on its own, and profiles pause during an A/B benchmark.
- **Write-ahead journal** (`%LOCALAPPDATA%\Headroom\tweak-journal.jsonl` (profiles in `profiles.json` beside it), human-readable). The exact prior state is flushed to disk *before* anything changes, so a crash mid-change is still revertable — including "this value didn't exist" (revert deletes it).
- **Verified or rolled back.** After applying, the setting is read back; if it didn't take, the old state is restored immediately and the attempt is logged as failed.
- **No stacking.** One active change per setting, so a revert always lands on the true original.
- **Surgical.** Shared settings strings (e.g. `DirectXUserGlobalSettings`) are edited field-by-field; other fields are preserved.

### How the benchmark decides
- **Local block bootstrap** (Paparoditis & Politis, 2002). Frames are resampled in ~1 s blocks (consecutive frames aren't independent), and block *k* is only swapped with blocks *k ± 2* from runs on the same side, so the route's heavy and light sections stay in place. Plain block resampling would mix them and report scene variation as uncertainty.
- **Two bars to clear.** "Better" or "Worse" needs the 95% interval to exclude zero *and* an effect big enough to matter (≥ 2% average FPS, ≥ 3% 1% lows, stutters ≥ 20% of baseline). Real but tiny effects are reported as no real difference.
- **Honest about noise.** Warns about battery runs, too-short runs, a single run per side, runs on the same side disagreeing by > 5%, and the GPU running ≥ 8 °C hotter on one side. 0.1% lows are shown but don't count toward the verdict unless there are ~20,000 frames per side.
- **Tested against noise.** In the test suite, 12 comparisons of identical setups yield at most one false "Better/Worse", while a real 10% change is always detected.
- Sessions are saved after every run (`Documents\Headroomenchmarks\`), with `result.json` when complete.

## Build from source

Needs the .NET 10 SDK.

```powershell
dotnet test
dotnet run --project src/Headroom.App
```

Single self-contained exe (what the releases ship):

```powershell
dotnet publish src/Headroom.App -c Release -r win-x64 -o dist -p:DebugType=none
```

## Releasing an update

1. Commit your changes.
2. Tag and push: `git tag v1.0.1` then `git push origin main --tags`.
3. The **Release** workflow tests, builds `Headroom.exe` with that version, writes `Headroom.exe.sha256`, and publishes the GitHub Release.
4. Every copy of Headroom sees it on its next start (or *Check for updates*).

The updater only installs releases whose tag is a higher version than the running one and that include both `Headroom.exe` and `Headroom.exe.sha256`. Pre-releases and drafts are ignored.

## Roadmap
1. ✅ Inventory, telemetry, frame capture, dashboard (read-only)
2. ✅ Bottleneck attribution engine: ranked diagnosis with evidence, live and from captures
3. ✅ Tweak engine: tweak catalog, write-ahead journal, verified apply, one-click revert (safe tier only)
4. ✅ A/B benchmark harness: ABBA runs, local block bootstrap, confidence intervals, keep/undo
5. ✅ Per-game profiles, advanced (reboot) tier with restore points, settings advisor and hardware guide, tray and autostart
6. ✅ Redesign (custom title bar, sidebar, logo), single-file exe, in-app updater from GitHub Releases
