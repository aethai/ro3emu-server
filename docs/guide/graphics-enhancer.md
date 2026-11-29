# Graphics enhancer (client, optional)

`Ro3Emu.ClientHooks` includes **GraphicsEnhancer**, an optional upgrade of the PC client's URP rendering at runtime. It is
not part of the original game and is **off by default**. Until a player turns it on (F10 or `/gfx`), it changes nothing:
the client keeps its own quality settings, LOD levels and frame cap.

The PC client (`ROO_PC`) inherits mobile-first settings. Character and monster models use the mobile LOD1 (`BattleBase`),
the sun's shadows are capped at 2048 px with few cascades, models cast flat blob shadows, texture budgets are small and
the frame rate is capped at 60 FPS.

## What the presets change

- **Enhanced** (the preset F10 turns on first): character and monster models load LODX (`ShowBase`/`Fur`) with
  4-bone skinning and cast real 3D shadows; 4096 px sun shadows in 4 cascades with soft shadows; SMAA High, FSR
  sharpening, SSAO, bloom, cloud shadows and SSR; 16x anisotropic filtering and a larger mipmap budget; the client's
  dynamic quality downgrade (`LC_QualityCtrl.UpdateDynamicQuality`) is neutralized.
- **Cinematic**: the same features at their highest values (longer shadow distance, shadows from more additional
  lights, a higher render scale and mipmap budget). It is the heaviest tier, meant for strong GPUs.
- **Vanilla**: the mobile settings, used as the benchmark baseline.

## Controls

| Action | Hotkey | Chat command |
| :--- | :---: | :--- |
| Turn on / cycle (Enhanced, Cinematic, Vanilla, off) | `F10` | `/gfx` or `/gfx toggle` |
| Pick a preset | - | `/gfx enhanced` (`1`), `/gfx cinematic` (`2`, `ultra`, `high`), `/gfx vanilla` (`0`, `low`) |
| Turn off | - | `/gfx off` |
| Performance HUD | `F9` | `/gfx perf` (`hud`, `fps`) |
| Benchmark | `F8` | `/gfx bench` |
| Last benchmark report | - | `/gfx report` |

`/render` and `/graphics` work like `/gfx`. The choice is saved in `PlayerPrefs` under `Ro3Emu.GraphicsPreset` (`-1` is
off). Turning it off stops all changes and keeps the client's own settings from the next start; values already changed
in the running client stay until it restarts. `RO3EMU_GRAPHICS_PRESET` (0-2) picks a preset for one run, and
`RO3EMU_GRAPHICS_FPS_HUD=1` shows the HUD.

## Benchmark

With the enhancer on, `F8` or `/gfx bench` measures Vanilla, Enhanced and Cinematic in turn: 30 warm-up frames and 240 measured frames each.
It then restores the previous preset and writes a comparison to `<game>/ro3emu/benchmark_report.md`.
`RO3EMU_AUTO_BENCHMARK=1` turns the enhancer on and runs the benchmark 8 s after start, for scripted measurements.
