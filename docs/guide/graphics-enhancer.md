# Real-Time URP Graphics Enhancer & Benchmark Suite

The PC client (`ROO_PC` / `RO3Emu-win-x64`) is built with Unity's Universal Render Pipeline (URP). By default, it inherits aggressive mobile-first optimization heuristics designed for low-power smartphones:
- Character and monster models are forced into mobile **LOD1 (`BattleBase`)** with single-bone or simplified skinning.
- Main directional light shadows are capped at **2048x2048** with only 2 cascades and hard edges.
- Player and monster models do not cast real 3D sun shadows (using flat projected blobs or disabled shadows).
- Texture streaming budgets and mipmap bias are severely constrained.
- Frame rates are clamped to 60 FPS.

`Ro3Emu.ClientHooks` includes **GraphicsEnhancer**, an in-engine graphics pipeline optimizer that intercepts and upgrades URP rendering assets and shaders at runtime on PC.

---

## Features

### 1. Character & Monster LODX (Fidelity Upgrade)
- Automatically swaps simplified `BattleBase` shaders on character and monster renderers with full **LODX `ShowBase` and `Fur` shaders**.
- Restores full 4-bone GPU vertex skinning (`SkinWeights.FourBones`) for smooth deformation during attacks and skill animations.
- Preserves transparency layers, hair/cape physics bones, and facial feature materials.

### 2. High-Resolution 3D Shadows
- **4K Shadow Maps**: Main directional light shadow resolution is upgraded to `4096 x 4096`.
- **4 Shadow Cascades**: Splits shadow distance into 4 balanced cascade zones (`0.067, 0.20, 0.467, 1.0`), eliminating shadow acne and perspective aliasing up close.
- **Soft Shadows (High Quality)**: Enables multi-tap percentage-closer filtering (PCF) for natural penumbra transitions.
- **Model Shadow Casting**: Forces `ShadowCastingMode.On` on all character, pet, and monster renderers.
- **Additional Lights Shadows**: Point and spot lights (campfires, magic AoE indicators, streetlamps) cast dynamic real-time shadows.

### 3. Anti-Aliasing & Image Reconstruction
- **SMAA High**: Subpixel Morphological Anti-Aliasing filters high-contrast geometry edges without blurring HUD or text elements.
- **FSR RCAS Sharpening**: Contrast Adaptive Sharpening restores fine detail in textures and armor engravings.
- **16x Anisotropic Filtering**: Forces full-quality texture sampling on tilted surfaces (roads, cobblestones, grass).

### 4. Dynamic Heuristic Neutralization
- Disables the client's internal `HLQS` (Happyengine Quality System) downgrade loops that force low-spec profiles during combat.

---

## Controls and In-Game Usage

| Action | Hotkey | Chat Command | Description |
| :--- | :---: | :---: | :--- |
| **Cycle Preset** | `F10` | `/gfx` | Switches between **Vanilla**, **Enhanced**, and **Cinematic**. |
| **Performance HUD** | `F9` | `/gfx hud` | Toggles the real-time diagnostic overlay (FPS, frame time, 1% low, memory, draw calls). |
| **Automated Benchmark** | `F8` | `/gfx bench` | Starts an automated 3-stage performance benchmark. |
| **Vanilla Preset** | - | `/gfx 0` or `/gfx vanilla` | Restores default client settings. |
| **Enhanced Preset** | - | `/gfx 1` or `/gfx enhanced` | 4K shadows, LODX, 4 cascades, SMAA High, 16x AF (Recommended). |
| **Cinematic Preset** | - | `/gfx 2` or `/gfx max` | Max shadow distance, additional lights shadows, maximum lod bias. |

Preferences are saved in `PlayerPrefs` under `Ro3Emu_GraphicsPreset` and persist across game launches.

---

## Benchmark Suite

Pressing `F8` or typing `/gfx bench` runs a standardized 3-stage evaluation:
1. **Stage 1: Vanilla Baseline (10 seconds)** - Measures default client performance.
2. **Stage 2: Enhanced Profile (10 seconds)** - Measures the standard Enhanced preset.
3. **Stage 3: Stress Profile (10 seconds)** - Measures max cascades, uncapped shadows, and high-density rendering.

Upon completion, a detailed comparison is logged to the console and saved to:
`%USERPROFILE%/AppData/LocalLow/Gravity/Ragnarok/Benchmark_Results.json`
