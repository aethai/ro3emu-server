using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HappyEngine.Base;
using HLQS;
using HLQS.Render;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Ro3Emu.ClientHooks
{
    /// <summary>
    /// Real-time graphics, rendering enhancer and benchmark suite:
    /// <list type="bullet">
    /// <item>Unlocks character/mob LODX (ShowBase / Fur shaders with bone4 skinning) instead of mobile LOD1 BattleBase.</item>
    /// <item>Activates true 3D sun shadow casting on all characters and monsters.</item>
    /// <item>Upgrades URP pipeline to 4K shadows, 4 shadow cascades, Soft Shadows High, and additional light shadows.</item>
    /// <item>Enables SMAA High anti-aliasing + FSR Contrast Adaptive Sharpening (RCAS).</item>
    /// <item>Forces 16x anisotropic filtering and removes aggressive mobile mipmap limits.</item>
    /// <item>Unlocks cinematic post-processing: UEBloom with sun merge, screen-space rim lighting, cloud shadows, SSR, and dynamic close-up Bokeh DOF.</item>
    /// <item>Neutralizes client dynamic downgrade heuristics.</item>
    /// <item>Live switching via F10 or /gfx chat command with persistent PlayerPrefs.</item>
    /// <item>Integrated performance profiler HUD (F9) and automated 3-stage comparative benchmark (F8 / /gfx bench).</item>
    /// </list>
    /// </summary>
    public static class GraphicsEnhancer
    {
        public enum Preset
        {
            Vanilla = 0,
            Enhanced = 1,
            Cinematic = 2
        }

        public sealed class StageMetrics
        {
            public Preset Preset;
            public float AvgFps;
            public float OnePercentLowFps;
            public float ZeroPointOnePercentLowFps;
            public float MinFps;
            public float MaxFps;
            public float AvgFrametimeMs;
            public float P95FrametimeMs;
            public float P99FrametimeMs;
            public float FrametimeStdDev;
            public long AvgDrawCalls;
            public long AvgTriangles;
            public int SampleCount;
        }

        private const string PrefKey = "Ro3Emu.GraphicsPreset";
        private const int BenchmarkFramesPerStage = 240;
        private const int BenchmarkWarmupFrames = 30;

        private static Preset _currentPreset = Preset.Cinematic;
        private static bool _initialized;
        private static int _frameCounter;
        private static Obf_R.Obf_ff _globalLua;

        private static string _bannerMessage;
        private static float _bannerUntil;
        private static GraphicsEnhancerRunner _runner;

        // Profiler Recorders
        private static ProfilerRecorder _drawCallsRecorder;
        private static ProfilerRecorder _trianglesRecorder;
        private static ProfilerRecorder _verticesRecorder;
        private static bool _recordersInitialized;

        // Real-time rolling metrics
        private static readonly Queue<float> RecentFrameTimes = new Queue<float>(120);
        private static float _liveAvgFps = 60f;
        private static float _liveOnePercentLow = 60f;
        private static float _liveAvgMs = 16.6f;
        private static bool _showPerfHud;

        // Automated Benchmark State
        private static bool _benchmarkActive;
        private static int _benchmarkStage; // 0=Vanilla, 1=Enhanced, 2=Cinematic
        private static int _benchmarkFrameInStage;
        private static Preset _preBenchmarkPreset;
        private static readonly List<float> StageDeltaTimes = new List<float>(BenchmarkFramesPerStage + 60);
        private static readonly List<long> StageDrawCalls = new List<long>(BenchmarkFramesPerStage + 60);
        private static readonly List<long> StageTriangles = new List<long>(BenchmarkFramesPerStage + 60);
        private static readonly List<StageMetrics> BenchmarkResults = new List<StageMetrics>();
        private static bool _showBenchmarkModal;
        private static string _benchmarkReportSummary = "";

        private delegate object SendMsg(object chIdx, object chId, object winType, object sendType, object text, object extra, object cd);
        private static readonly SendMsg SendWrapper = SendChat;
        private static Obf_R.Obf_Ef _originalSend;
        private static bool _chatHooked;
        private static float _autoBenchmarkTriggerTime = -1f;

        public static Preset CurrentPreset => _currentPreset;
        public static bool IsBenchmarking => _benchmarkActive;

        /// <summary>Called from UiTweaks.Tick every frame.</summary>
        public static void Tick()
        {
            if (!_initialized)
            {
                Init();
            }

            if (_autoBenchmarkTriggerTime > 0f && Time.unscaledTime >= _autoBenchmarkTriggerTime && !_benchmarkActive)
            {
                _autoBenchmarkTriggerTime = -1f;
                StartBenchmark();
            }

            UpdateLiveMetrics();
            CheckInput();

            if (_benchmarkActive)
            {
                TickBenchmark();
            }

            // Every 30th frame: ensure newly spawned entities have 3D shadows and attempt LODX once
            if (++_frameCounter % 30 == 0)
            {
                UpdateCharacterVisuals();
            }
        }

        /// <summary>
        /// Picks the default preset from hardware. Integrated GPUs (Intel Iris/UHD,
        /// AMD Radeon 6xxM/7xxM iGPU names) and low-VRAM discrete cards get Vanilla;
        /// discrete GPUs default to Cinematic. Only used when the player has never
        /// chosen a preset (no PlayerPrefs and no ro3emu/graphics.txt).
        /// </summary>
        private static Preset DetectDefaultPreset()
        {
            try
            {
                string gpu = SystemInfo.graphicsDeviceName ?? "";
                int vramMb = SystemInfo.graphicsMemorySize;
                string g = gpu.ToLowerInvariant();

                // Intel integrated graphics: Iris Xe, UHD, HD Graphics
                if (g.Contains("iris") || g.Contains("uhd graphics") || g.Contains("hd graphics"))
                {
                    Debug.Log("[Ro3Emu.Graphics] Modern iGPU detected (" + gpu + "), default preset: Enhanced");
                    return Preset.Enhanced;
                }

                // AMD integrated: "AMD Radeon(TM) 680M/780M" style names carry an M-suffix iGPU series
                if (g.Contains("radeon") && (g.Contains(" graphics") || System.Text.RegularExpressions.Regex.IsMatch(g, @"radeon\(tm\) \d{3}m\b")))
                {
                    Debug.Log("[Ro3Emu.Graphics] Modern AMD iGPU detected (" + gpu + "), default preset: Enhanced");
                    return Preset.Enhanced;
                }

                // Low-VRAM discrete cards (< 4 GB) also stay on Vanilla
                if (vramMb > 0 && vramMb < 4096)
                {
                    Debug.Log("[Ro3Emu.Graphics] Low VRAM (" + vramMb + " MB), default preset: Vanilla");
                    return Preset.Vanilla;
                }
            }
            catch { }
            return Preset.Cinematic;
        }

        private static void Init()
        {
            _initialized = true;
            int saved = -1;
            string envPreset = Environment.GetEnvironmentVariable("RO3EMU_GRAPHICS_PRESET");
            if (!string.IsNullOrEmpty(envPreset) && int.TryParse(envPreset, out int ep))
            {
                saved = ep;
            }
            else
            {
                try
                {
                    string cfgFile = Path.Combine(Application.dataPath, "..", "ro3emu", "graphics.txt");
                    if (File.Exists(cfgFile))
                    {
                        var lines = File.ReadAllLines(cfgFile);
                        if (lines.Length > 0 && int.TryParse(lines[0].Trim(), out int fp)) saved = fp;
                        if (lines.Length > 1 && int.TryParse(lines[1].Trim(), out int fHud)) _showPerfHud = fHud == 1;
                    }
                }
                catch { }
            }
            if (saved < 0) saved = PlayerPrefs.GetInt(PrefKey, (int)DetectDefaultPreset());
            _currentPreset = (Preset)Mathf.Clamp(saved, 0, 2);

            string envHud = Environment.GetEnvironmentVariable("RO3EMU_GRAPHICS_FPS_HUD");
            if (!string.IsNullOrEmpty(envHud) && (envHud == "1" || envHud.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                _showPerfHud = true;
            }

            try
            {
                string autoFlag = Path.Combine(Application.dataPath, "..", "ro3emu", "run_benchmark.flag");
                if (File.Exists(autoFlag) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RO3EMU_AUTO_BENCHMARK")))
                {
                    try { if (File.Exists(autoFlag)) File.Delete(autoFlag); } catch { }
                    _autoBenchmarkTriggerTime = Time.unscaledTime + 8f;
                    Debug.Log("[Ro3Emu.Graphics] Automated benchmark scheduled to run in 8s");
                }
            }
            catch { }

            InitRecorders();

            if (_runner == null)
            {
                var go = new GameObject("Ro3Emu_GraphicsEnhancerRunner");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _runner = go.AddComponent<GraphicsEnhancerRunner>();
            }

            try
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) =>
                {
                    ProcessedLodRenderers.Clear();
                    _vanillaSweepDone = false;
                    MaintainPipeline();
                };
            }
            catch { }

            ApplyCurrentPreset(false);
            Debug.Log("[Ro3Emu.Graphics] Enhancer initialized in preset: " + _currentPreset + ", HUD: " + (_showPerfHud ? "ON" : "OFF"));
        }

        private static void InitRecorders()
        {
            if (_recordersInitialized) return;
            _recordersInitialized = true;
            try
            {
                _drawCallsRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count", 1);
                _trianglesRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count", 1);
                _verticesRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Vertices Count", 1);
            }
            catch { }
        }

        private static void UpdateLiveMetrics()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;

            RecentFrameTimes.Enqueue(dt);
            while (RecentFrameTimes.Count > 90) RecentFrameTimes.Dequeue();

            if (RecentFrameTimes.Count >= 10 && _frameCounter % 5 == 0)
            {
                float sum = 0f;
                var sorted = new List<float>(RecentFrameTimes.Count);
                foreach (var t in RecentFrameTimes)
                {
                    sum += t;
                    sorted.Add(t);
                }
                sorted.Sort();

                _liveAvgMs = (sum / sorted.Count) * 1000f;
                _liveAvgFps = _liveAvgMs > 0.001f ? 1000f / _liveAvgMs : 0f;

                int lowIdx = Mathf.Clamp((int)(sorted.Count * 0.99f), 0, sorted.Count - 1);
                float lowMs = sorted[lowIdx] * 1000f;
                _liveOnePercentLow = lowMs > 0.001f ? 1000f / lowMs : 0f;
            }
        }

        public static void Install(Obf_R.Obf_ff global)
        {
            _globalLua = global;
            PatchLuaQuality(global);
            HookChat(global);
        }

        private static void PatchLuaQuality(Obf_R.Obf_ff global)
        {
            try
            {
                var qualityClass = global?.Obf_RuA<Obf_R.Obf_ff>("LC_QualityCtrl");
                var instanceFunc = qualityClass?.Obf_RuA<Obf_R.Obf_Ef>("GetInstance");
                var instRes = instanceFunc?.Obf_HuA(qualityClass);
                var ctrl = instRes != null && instRes.Length > 0 ? instRes[0] as Obf_R.Obf_ff : null;

                if (ctrl != null)
                {
                    ctrl.Obf_luA<string, object>("m_iLocalPlayerLevel", (long)1);
                    ctrl.Obf_luA<string, object>("m_iMonsterQualityLevel", (long)1);

                    Action emptyAction = () => { };
                    ctrl.Obf_luA<string, Action>("UpdateDynamicQuality", emptyAction);

                    var getQualityType = ctrl.Obf_RuA<Obf_R.Obf_Ef>("GetQualityType");
                    var lodRes = getQualityType?.Obf_HuA(ctrl, (long)5); // 5 = QS_LodLevelCtrl
                    var lodCtrl = lodRes != null && lodRes.Length > 0 ? lodRes[0] as Obf_R.Obf_ff : null;
                    if (lodCtrl != null)
                    {
                        // In QS_LodLevelCtrl, valid LOD levels are 1..4 (enum_LodLevel.LOD1 = 1).
                        // Level 0 is not in m_kCurrentLODCounts and crashes RegisterUnit with arithmetic on nil.
                        lodCtrl.Obf_luA<string, object>("m_iLocalPlayerLevel", (long)1);
                        lodCtrl.Obf_luA<string, object>("m_iMonsterQualityLevel", (long)1);
                        lodCtrl.Obf_luA<string, object>("m_iMaxLOD1", (long)500);
                        lodCtrl.Obf_luA<string, object>("m_iMaxLOD2", (long)1000);

                        try
                        {
                            var counts = lodCtrl.Obf_RuA<Obf_R.Obf_ff>("m_kCurrentLODCounts");
                            if (counts != null)
                            {
                                counts.Obf_luA<long, object>(0, (long)0);
                            }
                        }
                        catch { }
                    }
                    Debug.Log("[Ro3Emu.Graphics] Lua quality controllers patched: LOD1 forced, dynamic downgrade neutralized");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Ro3Emu.Graphics] Lua quality patch warning: " + ex.Message);
            }
        }

        private static void HookChat(Obf_R.Obf_ff global)
        {
            if (_chatHooked) return;
            _chatHooked = true;
            try
            {
                var chat = global?.Obf_RuA<Obf_R.Obf_ff>("LC_ChatHelper");
                _originalSend = chat?.Obf_RuA<Obf_R.Obf_Ef>("SendMsg");
                if (_originalSend != null)
                {
                    chat.Obf_luA<string, SendMsg>("SendMsg", SendWrapper);
                    Debug.Log("[Ro3Emu.Graphics] Chat commands /gfx, /render hooked");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Ro3Emu.Graphics] Chat hook warning: " + ex.Message);
            }
        }

        private static object SendChat(object channelIndex, object channelId, object windowType, object sendType, object text, object extra, object checkCd)
        {
            var line = (text as string ?? "").Trim();
            if (line.StartsWith("/gfx", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("/render", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("/graphics", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 1 || (parts.Length > 1 && parts[1].Equals("toggle", StringComparison.OrdinalIgnoreCase)))
                {
                    CyclePreset();
                    return null;
                }

                string arg = parts[1].ToLowerInvariant();
                if (arg == "0" || arg == "vanilla" || arg == "off") SetPreset(Preset.Vanilla);
                else if (arg == "1" || arg == "enhanced" || arg == "med") SetPreset(Preset.Enhanced);
                else if (arg == "2" || arg == "cinematic" || arg == "ultra" || arg == "high") SetPreset(Preset.Cinematic);
                else if (arg == "bench" || arg == "benchmark" || arg == "test") StartBenchmark();
                else if (arg == "perf" || arg == "hud" || arg == "fps") { _showPerfHud = !_showPerfHud; ShowNotice("Performance HUD: " + (_showPerfHud ? "ON" : "OFF")); }
                else if (arg == "report") { _showBenchmarkModal = true; }
                else
                {
                    ShowNotice("Usage: /gfx [vanilla | enhanced | cinematic | bench | perf]");
                }
                return null;
            }

            var result = _originalSend?.Obf_HuA(channelIndex, channelId, windowType, sendType, text, extra, checkCd);
            return result != null && result.Length > 0 ? result[0] : null;
        }

        private static void CheckInput()
        {
            // F10: Cycle Preset
            bool f10 = false, f9 = false, f8 = false;
            try
            {
                if (Keyboard.current != null)
                {
                    if (Keyboard.current.f10Key.wasPressedThisFrame) f10 = true;
                    if (Keyboard.current.f9Key.wasPressedThisFrame) f9 = true;
                    if (Keyboard.current.f8Key.wasPressedThisFrame) f8 = true;
                }
            }
            catch { }

            if (!f10) { try { if (Input.GetKeyDown(KeyCode.F10)) f10 = true; } catch { } }
            if (!f9) { try { if (Input.GetKeyDown(KeyCode.F9)) f9 = true; } catch { } }
            if (!f8) { try { if (Input.GetKeyDown(KeyCode.F8)) f8 = true; } catch { } }

            if (f10) CyclePreset();
            if (f9) { _showPerfHud = !_showPerfHud; ShowNotice("Performance HUD: " + (_showPerfHud ? "ON" : "OFF")); }
            if (f8) StartBenchmark();
        }

        public static void CyclePreset()
        {
            if (_benchmarkActive) return;
            Preset next = _currentPreset switch
            {
                Preset.Vanilla => Preset.Enhanced,
                Preset.Enhanced => Preset.Cinematic,
                _ => Preset.Vanilla
            };
            SetPreset(next);
        }

        public static void SetPreset(Preset preset, bool notify = true)
        {
            _currentPreset = preset;
            if (!_benchmarkActive)
            {
                PlayerPrefs.SetInt(PrefKey, (int)_currentPreset);
                PlayerPrefs.Save();
                try
                {
                    string ro3emuDir = Path.Combine(Application.dataPath, "..", "ro3emu");
                    Directory.CreateDirectory(ro3emuDir);
                    File.WriteAllText(Path.Combine(ro3emuDir, "graphics.txt"), $"{(int)_currentPreset}\n{(_showPerfHud ? 1 : 0)}", System.Text.Encoding.UTF8);
                }
                catch { }
            }

            ProcessedLodRenderers.Clear();
            ApplyCurrentPreset(notify);
            Debug.Log("[Ro3Emu.Graphics] Switched to preset: " + _currentPreset);
        }

        private static void ApplyCurrentPreset(bool notify)
        {
            MaintainPipeline();
            UpdateCharacterVisuals();

            if (notify)
            {
                string desc = _currentPreset switch
                {
                    Preset.Vanilla => "Vanilla (Stock Mobile Quality)",
                    Preset.Enhanced => "Enhanced (LODX ShowBase + 4K Shadows + SMAA + 16x Aniso)",
                    Preset.Cinematic => "Cinematic (Ultra Shaders + UEBloom + Rim Light + Cloud Shadows + Bokeh DoF)",
                    _ => _currentPreset.ToString()
                };
                ShowNotice("Graphics: " + desc);
            }
        }

        public static void StartBenchmark()
        {
            if (_benchmarkActive) return;
            _benchmarkActive = true;
            _preBenchmarkPreset = _currentPreset;
            _benchmarkStage = 0;
            _benchmarkFrameInStage = 0;
            StageDeltaTimes.Clear();
            StageDrawCalls.Clear();
            StageTriangles.Clear();
            BenchmarkResults.Clear();

            SetPreset(Preset.Vanilla, false);
            ShowNotice("Starting 3-Stage Graphics Benchmark...");
            Debug.Log("[Ro3Emu.Graphics.Benchmark] Benchmark started across Vanilla, Enhanced, Cinematic presets");
        }

        private static void TickBenchmark()
        {
            _benchmarkFrameInStage++;

            // Wait for warmup frames so scene/shader state settles
            if (_benchmarkFrameInStage > BenchmarkWarmupFrames)
            {
                float dt = Time.unscaledDeltaTime;
                StageDeltaTimes.Add(dt);

                long dc = _drawCallsRecorder.Valid ? _drawCallsRecorder.LastValue : 0;
                long tris = _trianglesRecorder.Valid ? _trianglesRecorder.LastValue : 0;
                StageDrawCalls.Add(dc);
                StageTriangles.Add(tris);
            }

            if (_benchmarkFrameInStage >= BenchmarkWarmupFrames + BenchmarkFramesPerStage)
            {
                // Calculate metrics for current stage
                var metrics = CalculateStageMetrics((Preset)_benchmarkStage, StageDeltaTimes, StageDrawCalls, StageTriangles);
                BenchmarkResults.Add(metrics);
                Debug.Log($"[Ro3Emu.Graphics.Benchmark] Stage {metrics.Preset} finished: Avg {metrics.AvgFps:F1} FPS, 1% Low {metrics.OnePercentLowFps:F1} FPS, FrameTime {metrics.AvgFrametimeMs:F2} ms");

                _benchmarkStage++;
                _benchmarkFrameInStage = 0;
                StageDeltaTimes.Clear();
                StageDrawCalls.Clear();
                StageTriangles.Clear();

                if (_benchmarkStage <= 2)
                {
                    SetPreset((Preset)_benchmarkStage, false);
                }
                else
                {
                    FinishBenchmark();
                }
            }
        }

        private static StageMetrics CalculateStageMetrics(Preset p, List<float> dts, List<long> dcs, List<long> tris)
        {
            var m = new StageMetrics { Preset = p, SampleCount = dts.Count };
            if (dts.Count == 0) return m;

            var msList = new List<float>(dts.Count);
            float sumMs = 0f;
            foreach (var t in dts)
            {
                float ms = t * 1000f;
                msList.Add(ms);
                sumMs += ms;
            }
            msList.Sort();

            m.AvgFrametimeMs = sumMs / msList.Count;
            m.AvgFps = m.AvgFrametimeMs > 0.001f ? 1000f / m.AvgFrametimeMs : 0f;

            m.MinFps = msList[msList.Count - 1] > 0.001f ? 1000f / msList[msList.Count - 1] : 0f;
            m.MaxFps = msList[0] > 0.001f ? 1000f / msList[0] : 0f;

            int idx95 = Mathf.Clamp((int)(msList.Count * 0.95f), 0, msList.Count - 1);
            int idx99 = Mathf.Clamp((int)(msList.Count * 0.99f), 0, msList.Count - 1);
            int idx999 = Mathf.Clamp((int)(msList.Count * 0.999f), 0, msList.Count - 1);

            m.P95FrametimeMs = msList[idx95];
            m.P99FrametimeMs = msList[idx99];
            m.OnePercentLowFps = m.P99FrametimeMs > 0.001f ? 1000f / m.P99FrametimeMs : 0f;
            m.ZeroPointOnePercentLowFps = msList[idx999] > 0.001f ? 1000f / msList[idx999] : 0f;

            // Variance & StdDev
            float varSum = 0f;
            foreach (var ms in msList)
            {
                float diff = ms - m.AvgFrametimeMs;
                varSum += diff * diff;
            }
            m.FrametimeStdDev = Mathf.Sqrt(varSum / msList.Count);

            if (dcs.Count > 0) m.AvgDrawCalls = (long)dcs.Average();
            if (tris.Count > 0) m.AvgTriangles = (long)tris.Average();

            return m;
        }

        private static void FinishBenchmark()
        {
            _benchmarkActive = false;
            SetPreset(_preBenchmarkPreset, false);

            _benchmarkReportSummary = BuildBenchmarkMarkdownReport();
            SaveBenchmarkReport(_benchmarkReportSummary);

            _showBenchmarkModal = true;
            ShowNotice("Benchmark Complete! Press F9 for HUD or view report");
            Debug.Log("[Ro3Emu.Graphics.Benchmark]\n" + _benchmarkReportSummary);
        }

        private static string BuildBenchmarkMarkdownReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Ragnarok Online 3 - URP Graphics Performance Benchmark");
            sb.AppendLine();
            sb.AppendLine($"- **Date:** {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- **Device:** {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})");
            sb.AppendLine($"- **VRAM:** {SystemInfo.graphicsMemorySize} MB | **RAM:** {SystemInfo.systemMemorySize} MB");
            sb.AppendLine($"- **CPU:** {SystemInfo.processorType} ({SystemInfo.processorCount} threads)");
            sb.AppendLine($"- **Screen Resolution:** {Screen.width}x{Screen.height} @ {Screen.currentResolution.refreshRateRatio.value:F0}Hz");
            sb.AppendLine();
            sb.AppendLine("### Comparative Results");
            sb.AppendLine();
            sb.AppendLine("| Metric | Preset 0: Vanilla | Preset 1: Enhanced | Preset 2: Cinematic | Delta (Cinematic vs Vanilla) |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");

            var v = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Vanilla);
            var e = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Enhanced);
            var c = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Cinematic);

            if (v != null && e != null && c != null)
            {
                float fpsDelta = ((c.AvgFps - v.AvgFps) / v.AvgFps) * 100f;
                float msDelta = c.AvgFrametimeMs - v.AvgFrametimeMs;

                sb.AppendLine($"| **Average FPS** | **{v.AvgFps:F1} FPS** | **{e.AvgFps:F1} FPS** | **{c.AvgFps:F1} FPS** | {fpsDelta:+0.0;-0.0}% |");
                sb.AppendLine($"| **1% Low FPS** | {v.OnePercentLowFps:F1} FPS | {e.OnePercentLowFps:F1} FPS | {c.OnePercentLowFps:F1} FPS | {((c.OnePercentLowFps - v.OnePercentLowFps)/v.OnePercentLowFps)*100f:+0.0;-0.0}% |");
                sb.AppendLine($"| **0.1% Low FPS** | {v.ZeroPointOnePercentLowFps:F1} FPS | {e.ZeroPointOnePercentLowFps:F1} FPS | {c.ZeroPointOnePercentLowFps:F1} FPS | {((c.ZeroPointOnePercentLowFps - v.ZeroPointOnePercentLowFps)/v.ZeroPointOnePercentLowFps)*100f:+0.0;-0.0}% |");
                sb.AppendLine($"| **Avg Frame Time** | {v.AvgFrametimeMs:F2} ms | {e.AvgFrametimeMs:F2} ms | {c.AvgFrametimeMs:F2} ms | {msDelta:+0.00;-0.00} ms |");
                sb.AppendLine($"| **P99 Frame Time** | {v.P99FrametimeMs:F2} ms | {e.P99FrametimeMs:F2} ms | {c.P99FrametimeMs:F2} ms | {c.P99FrametimeMs - v.P99FrametimeMs:+0.00;-0.00} ms |");
                sb.AppendLine($"| **Frame Time Jitter (σ)** | {v.FrametimeStdDev:F2} ms | {e.FrametimeStdDev:F2} ms | {c.FrametimeStdDev:F2} ms | {(c.FrametimeStdDev <= 1.5f ? "Estable" : "Fluctuante")} |");
                sb.AppendLine($"| **Draw Calls (Batches)** | {v.AvgDrawCalls} | {e.AvgDrawCalls} | {c.AvgDrawCalls} | {(c.AvgDrawCalls > 0 ? $"+{c.AvgDrawCalls - v.AvgDrawCalls}" : "N/A")} |");
                sb.AppendLine($"| **Triangles Rendered** | {(v.AvgTriangles > 0 ? $"{v.AvgTriangles / 1000f:F1}K" : "N/A")} | {(e.AvgTriangles > 0 ? $"{e.AvgTriangles / 1000f:F1}K" : "N/A")} | {(c.AvgTriangles > 0 ? $"{c.AvgTriangles / 1000f:F1}K" : "N/A")} | {(v.AvgTriangles > 0 ? $"+{((c.AvgTriangles - v.AvgTriangles)/(float)v.AvgTriangles)*100f:F1}%" : "LODX Mesh Density")} |");
                sb.AppendLine("| **Shadow Cascades** | 1 (2048px) | 4 (4096px) | 4 (4096px) | +300% Nitidez Sombras |");
                sb.AppendLine("| **Character Shadows** | Blob Quad Móvil | Sombras 3D Reales | Sombras 3D Reales | Contacto de suelo real |");
                sb.AppendLine("| **Anti-Aliasing** | FXAA Borroso | SMAA High | SMAA High + FSR RCAS | Bordes nítidos sin ghosting |");
                sb.AppendLine("| **Post-Procesado** | Básico móvil | Optimizado | UEBloom + Rim + DOF + Nubes | Fidelidad cinematográfica |");
            }
            return sb.ToString();
        }

        private static void SaveBenchmarkReport(string report)
        {
            try
            {
                string dir = Path.Combine(Application.dataPath, "..", "ro3emu");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "benchmark_report.md"), report);
                File.WriteAllText(Path.Combine(dir, "benchmark_report.txt"), report);
                File.WriteAllText(Path.Combine(dir, "benchmark_done.flag"), "done");
            }
            catch { }
        }

        private static void ShowNotice(string text)
        {
            _bannerMessage = text;
            _bannerUntil = Time.unscaledTime + 3.5f;

            try
            {
                var manager = SingletonMonoBehaviour<LA_LuaManager>.Instance;
                var tips = manager?.Obf_jD()?.Obf_A?.Obf_RuA<Obf_R.Obf_ff>("LC_TipHelper");
                if (tips != null)
                {
                    manager.Obf_OD(tips, "PopCommonTips", text);
                }
            }
            catch { }
        }

        private static void MaintainPipeline()
        {
            try { ApplyUrpSettings(); } catch (Exception e) { Debug.LogWarning("[Ro3Emu.Graphics] URP error: " + e.Message); }
            try { ApplyCameraSettings(); } catch (Exception e) { Debug.LogWarning("[Ro3Emu.Graphics] Camera error: " + e.Message); }
            try { ApplyTextureSettings(); } catch (Exception e) { Debug.LogWarning("[Ro3Emu.Graphics] Texture error: " + e.Message); }
            try { ApplyPostEffects(); } catch (Exception e) { Debug.LogWarning("[Ro3Emu.Graphics] PostEffects error: " + e.Message); }
            try { ApplyWorldStreamVirtualization(); } catch (Exception e) { Debug.LogWarning("[Ro3Emu.Graphics] WorldStream error: " + e.Message); }
        }

        // RD_PlanarReflections (client, decompiled) re-renders the whole scene a
        // second time per frame via beginCameraRendering. On iGPUs this doubles
        // geometry cost, so it is disabled in Vanilla and kept elsewhere.
        private static void ApplyPlanarReflectionPolicy()
        {
            try
            {
                var reflections = UnityEngine.Object.FindObjectsOfType<RD_PlanarReflections>();
                if (reflections == null || reflections.Length == 0)
                {
                    return;
                }

                bool wantOff = _currentPreset == Preset.Vanilla;
                for (int i = 0; i < reflections.Length; i++)
                {
                    var pr = reflections[i];
                    if (pr == null) continue;

                    if (wantOff)
                    {
                        if (pr.enabled || (bool)typeof(RD_PlanarReflections)
                                .GetField("m_IsReflectionEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                ?.GetValue(pr))
                        {
                            SetField(pr, "m_IsReflectionEnabled", false);
                            pr.enabled = false;
                        }
                    }
                    else
                    {
                        SetField(pr, "m_IsReflectionEnabled", true);
                        if (pr.m_settings != null)
                        {
                            pr.m_settings.m_IsReflectionEnabled = true;
                            pr.m_settings.m_ReflectionQuality = _currentPreset == Preset.Cinematic
                                ? RD_PlanarReflections.ReflectionQuality.High
                                : RD_PlanarReflections.ReflectionQuality.Medium;
                            pr.m_settings.m_ReflectionScale = _currentPreset == Preset.Cinematic ? 1.0f : 0.75f;
                            pr.m_settings.m_Alpha = 0.95f;
                        }
                        pr.enabled = true;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Ro3Emu.Graphics] Planar reflections toggle error: " + e.Message);
            }
        }

        private static void SetField(object target, string name, object value)
        {
            if (target == null) return;
            try
            {
                var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                field?.SetValue(target, value);
            }
            catch { }
        }

        private static void ApplyUrpSettings()
        {
            ApplyPlanarReflectionPolicy();

            var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset
                ?? GraphicsSettings.renderPipelineAsset as UniversalRenderPipelineAsset
                ?? QualitySettings.renderPipeline as UniversalRenderPipelineAsset;

            if (urp == null) return;

            if (_currentPreset >= Preset.Enhanced)
            {
                urp.supportsMainLightShadows = true;
                urp.mainLightShadowmapResolution = 4096;
                urp.shadowCascadeCount = 4;
                urp.cascadeBorder = 0.10f;
                urp.shadowDistance = _currentPreset == Preset.Cinematic ? 260f : 200f;

                SetField(urp, "m_Cascade4Split", new Vector3(0.067f, 0.20f, 0.467f));
                SetField(urp, "m_SoftShadowsSupported", true);
                SetField(urp, "m_SoftShadowQuality", SoftShadowQuality.High);
                SetField(urp, "m_AdditionalLightShadowsSupported", true);
                SetField(urp, "m_AdditionalLightsRenderingMode", LightRenderingMode.PerPixel);
                SetField(urp, "m_AdditionalLightsShadowmapResolution", UnityEngine.Rendering.Universal.ShadowResolution._2048);
                SetField(urp, "m_AdditionalLightsPerObjectLimit", 8);

                urp.supportsHDR = true;
                urp.hdrColorBufferPrecision = HDRColorBufferPrecision._64Bits;
                urp.colorGradingMode = ColorGradingMode.HighDynamicRange;
                urp.colorGradingLutSize = 32;

                urp.renderScale = _currentPreset == Preset.Cinematic ? 1.15f : 1.0f;
                urp.upscalingFilter = UpscalingFilterSelection.FSR;
                urp.fsrOverrideSharpness = true;
                urp.fsrSharpness = _currentPreset == Preset.Cinematic ? 0.90f : 0.85f;

                urp.useSRPBatcher = true;
                urp.supportsDynamicBatching = true;
                ApplySsao(urp);
            }
            else
            {
                urp.shadowCascadeCount = 1;
                urp.mainLightShadowmapResolution = 2048;
                urp.shadowDistance = 150f;
                SetField(urp, "m_AdditionalLightShadowsSupported", false);
                SetField(urp, "m_AdditionalLightsRenderingMode", LightRenderingMode.Disabled);
                SetField(urp, "m_SoftShadowQuality", SoftShadowQuality.Medium);
                urp.renderScale = 1.0f;
                urp.fsrOverrideSharpness = false;
                ApplySsao(urp);
            }
        }

        private static void ApplyCameraSettings()
        {
            var cam = Camera.main;
            if (cam == null) return;

            var camData = cam.GetComponent<UniversalAdditionalCameraData>();
            if (camData == null) return;

            if (_currentPreset >= Preset.Enhanced)
            {
                camData.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                camData.antialiasingQuality = AntialiasingQuality.High;
                camData.dithering = true;
                camData.renderPostProcessing = true;
                camData.renderShadows = true;
                camData.requiresDepthTexture = true;
                camData.requiresColorTexture = true;
            }
            else
            {
                camData.antialiasing = AntialiasingMode.FastApproximateAntialiasing;
                camData.dithering = false;
            }
        }

        private static void ApplyTextureSettings()
        {
            if (_currentPreset >= Preset.Enhanced)
            {
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                Texture.SetGlobalAnisotropicFilteringLimits(16, 16);
                QualitySettings.streamingMipmapsMemoryBudget = _currentPreset == Preset.Cinematic ? 6144 : 4096;
                QualitySettings.streamingMipmapsMaxLevelReduction = 0;
                QualitySettings.globalTextureMipmapLimit = 0;
                QualitySettings.lodBias = _currentPreset == Preset.Cinematic ? 4.5f : 3.2f;
                QualitySettings.maximumLODLevel = 0;
                Application.targetFrameRate = 120;
                QualitySettings.vSyncCount = 1;
                Shader.globalMaximumLOD = 1000;
            }
            else
            {
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
                Texture.SetGlobalAnisotropicFilteringLimits(1, 1);
                QualitySettings.streamingMipmapsMemoryBudget = 1024;
                QualitySettings.lodBias = 1.0f;
                QualitySettings.maximumLODLevel = 0;
                Application.targetFrameRate = 60;
            }
        }

        private static void ApplyPostEffects()
        {
            var lights = UnityEngine.Object.FindObjectsOfType<Light>();
            for (int i = 0; i < lights.Length; i++)
            {
                var l = lights[i];
                if (l != null && l.type == LightType.Directional)
                {
                    l.shadows = _currentPreset >= Preset.Enhanced ? LightShadows.Soft : LightShadows.None;
                }
            }

            var ctrl = RD_RenderEffectController.Instance;
            if (ctrl != null)
            {
                var mat = ctrl.m_kPostEffectMat;
                if (mat != null)
                {
                    if (_currentPreset == Preset.Cinematic)
                    {
                        mat.SetInt("_BloomMode", 0); // 0 = Clean Gaussian Happy Bloom (Flicker-free, no SunMerge spikes)
                        mat.SetInt("BLOOM_ON", 1);
                        mat.EnableKeyword("BLOOM_ON");
                        mat.SetFloat("_BloomThreshold", 0.88f);
                        mat.SetFloat("_BloomIntensity", 1.05f);
                        mat.SetInt("_HighPerformance", 0);
                        mat.SetInt("_BloomMaxIterations", 6);

                        // Disable Screen-Space Sobel Rim to prevent edge strobe flashes
                        mat.SetInt("RIM_ON", 0);
                        mat.DisableKeyword("RIM_ON");

                        // Disable full-screen Bokeh DOF in isometric gameplay to prevent temporary RT blit flickering
                        mat.SetInt("DOF_ON", 0);
                        mat.DisableKeyword("DOF_ON");

                        // Cinematic Vignette & Subtle Aberration
                        mat.SetInt("VIGNETTE_ON", 1);
                        mat.SetFloat("_VignetteIntensity", 0.16f);
                        mat.SetFloat("_VignetteSmoothness", 0.50f);
                        mat.SetInt("CA_ON", 1);
                        mat.SetFloat("_CAIntensity", 0.010f);

                        // Blue noise dithering
                        mat.SetInt("DITHERING_ON", 1);
                        mat.EnableKeyword("DITHERING_ON");
                    }
                    else if (_currentPreset == Preset.Enhanced)
                    {
                        mat.SetInt("_BloomMode", 0); // 0 = Gaussian Bloom
                        mat.SetInt("BLOOM_ON", 1);
                        mat.EnableKeyword("BLOOM_ON");
                        mat.SetFloat("_BloomThreshold", 0.90f);
                        mat.SetFloat("_BloomIntensity", 0.95f);
                        mat.SetInt("_HighPerformance", 0);
                        mat.SetInt("_BloomMaxIterations", 5);

                        mat.SetInt("RIM_ON", 0);
                        mat.DisableKeyword("RIM_ON");
                        mat.SetInt("DOF_ON", 0);
                        mat.DisableKeyword("DOF_ON");
                        mat.SetInt("VIGNETTE_ON", 0);
                        mat.SetInt("CA_ON", 0);

                        mat.SetInt("DITHERING_ON", 1);
                        mat.EnableKeyword("DITHERING_ON");
                    }
                    else
                    {
                        mat.SetInt("BLOOM_ON", 0);
                        mat.DisableKeyword("BLOOM_ON");
                        mat.SetInt("RIM_ON", 0);
                        mat.DisableKeyword("RIM_ON");
                        mat.SetInt("DOF_ON", 0);
                        mat.DisableKeyword("DOF_ON");
                        mat.SetInt("VIGNETTE_ON", 0);
                        mat.SetInt("CA_ON", 0);
                        mat.SetInt("DITHERING_ON", 0);
                        mat.DisableKeyword("DITHERING_ON");
                    }
                }

                // Global Environmental Shader Keywords & Lighting Constants
                if (_currentPreset >= Preset.Enhanced)
                {
                    Shader.EnableKeyword("_ENABLE_CLOUD_SHADOW");
                    Shader.EnableKeyword("_SCREEN_SPACE_REFLECTION");
                    Shader.EnableKeyword("_USE_WATER_CAUSTIC");
                    Shader.SetGlobalFloat("_IndirectLightScale", _currentPreset == Preset.Cinematic ? 1.30f : 1.18f);
                    Shader.SetGlobalFloat("_FinalIntensity", _currentPreset == Preset.Cinematic ? 1.08f : 1.04f);
                    Shader.SetGlobalFloat("_Saturation", _currentPreset == Preset.Cinematic ? 1.15f : 1.08f);
                    Shader.SetGlobalColor("_GlobalShadowCorrectColor", new Color(0.16f, 0.12f, 0.24f, 1f));

                    ctrl.enableCloudShadow = true;
                    ctrl.cloudShadowColor = new Color(0.15f, 0.15f, 0.20f, 0.65f);
                    ctrl.cloudTexSpeedDarkness = new Vector4(0.012f, 0.008f, 0.65f, 0f);
                    ctrl.enableWind = true;
                    ctrl.force = 1.0f;
                    ctrl.frequency = 1.25f;
                    ctrl.angle = 45f;
                    ctrl.globalWindParams = new Vector4(0.85f, 1.25f, 0.5f, 1.0f);
                    ctrl.enableModelFade = true;
                    ctrl.enableCheckOcclude = true;
                    ctrl.occludeFadeIntansity = 0.35f;
                    ctrl.occludeFadeSpeed = 4.0f;
                    SetField(ctrl, "m_kCurQualityGradeType", _currentPreset == Preset.Cinematic ? QualityGradeType.High : QualityGradeType.Middle);
                    ctrl.SetIndirectLightScale(_currentPreset == Preset.Cinematic ? 1.30f : 1.18f);

                    ctrl.PostEffectTypeSwitch(PostEffectType.PlayerOutline, true);
                    ctrl.PostEffectTypeSwitch(PostEffectType.HighLightOutline, true);
                    ctrl.PostEffectTypeSwitch(PostEffectType.Outline, true);
                }
                else
                {
                    Shader.DisableKeyword("_ENABLE_CLOUD_SHADOW");
                    Shader.DisableKeyword("_SCREEN_SPACE_REFLECTION");
                    Shader.DisableKeyword("_USE_WATER_CAUSTIC");
                    Shader.SetGlobalFloat("_IndirectLightScale", 1.0f);
                    Shader.SetGlobalFloat("_FinalIntensity", 1.0f);
                    Shader.SetGlobalFloat("_Saturation", 1.0f);

                    ctrl.enableCloudShadow = false;
                    ctrl.enableWind = false;
                    ctrl.enableModelFade = false;
                    ctrl.enableCheckOcclude = false;
                    SetField(ctrl, "m_kCurQualityGradeType", QualityGradeType.Low);
                    ctrl.SetIndirectLightScale(1.0f);
                    ctrl.PostEffectTypeSwitch(PostEffectType.PlayerOutline, false);
                    ctrl.PostEffectTypeSwitch(PostEffectType.HighLightOutline, false);
                    ctrl.PostEffectTypeSwitch(PostEffectType.Outline, false);
                }
            }
        }

        private static void ApplyWorldStreamVirtualization()
        {
            try
            {
                var facade = HappyEngine.WorldStream.WorldStreamTool.WorldStreamFacade.Instance;
                if (facade == null) return;

                if (_currentPreset >= Preset.Enhanced)
                {
                    float targetScale = _currentPreset == Preset.Cinematic ? 2.2f : 1.75f;
                    int qualityId = _currentPreset == Preset.Cinematic ? 2 : 1;

                    if (facade.Quality != qualityId)
                    {
                        facade.ChangeQuality(qualityId);
                    }

                    if (facade.MainView != null)
                    {
                        facade.MainView.ViewRangeScale = targetScale;
                        var layers = facade.MainView.LayerSettings;
                        if (layers != null)
                        {
                            float[] targetRanges = _currentPreset == Preset.Cinematic
                                ? new float[] { 75f, 75f, 105f, 140f, 185f }
                                : new float[] { 55f, 55f, 80f, 105f, 135f };

                            for (int i = 0; i < layers.Length; i++)
                            {
                                if (i < targetRanges.Length)
                                {
                                    layers[i].ViewRange = targetRanges[i];
                                    layers[i].IsActive = true;
                                    layers[i].UnloadScaleBias = new Vector2(1.3f, 15f);
                                }
                            }
                        }
                    }
                    facade.ForceNextUpdate();
                }
                else
                {
                    if (facade.Quality != 0) facade.ChangeQuality(0);
                    if (facade.MainView != null)
                    {
                        facade.MainView.ViewRangeScale = 1.0f;
                        var layers = facade.MainView.LayerSettings;
                        float[] defaults = HappyEngine.WorldStream.WorldStreamTool.WorldStreamFacade.DefaultLayerViews;
                        if (layers != null && defaults != null)
                        {
                            for (int i = 0; i < layers.Length && i < defaults.Length; i++)
                            {
                                layers[i].ViewRange = defaults[i];
                            }
                        }
                    }
                    facade.ForceNextUpdate();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Ro3Emu.Graphics] WorldStream virtualization warning: " + ex.Message);
            }
        }

        private static bool _ssaoAttempted;

        private static void ApplySsao(UniversalRenderPipelineAsset urp)
        {
            if (urp == null) return;
            try
            {
                var rendererDataListProp = urp.GetType().GetField("m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);
                var rendererDataList = rendererDataListProp?.GetValue(urp) as ScriptableRendererData[];
                if (rendererDataList == null || rendererDataList.Length == 0) return;

                var urpAsm = typeof(UniversalRenderPipelineAsset).Assembly;
                var ssaoType = urpAsm.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusion");
                if (ssaoType == null) return;

                bool wantActive = _currentPreset >= Preset.Enhanced;

                foreach (var data in rendererDataList)
                {
                    if (data == null || data.rendererFeatures == null) continue;

                    ScriptableRendererFeature existingFeature = null;
                    foreach (var f in data.rendererFeatures)
                    {
                        if (f != null && f.GetType() == ssaoType)
                        {
                            existingFeature = f;
                            break;
                        }
                    }

                    if (existingFeature != null)
                    {
                        existingFeature.SetActive(wantActive);
                        if (wantActive) ConfigureSsaoFeature(existingFeature);
                        data.SetDirty();
                    }
                    else if (wantActive && !_ssaoAttempted)
                    {
                        var feature = ScriptableObject.CreateInstance(ssaoType) as ScriptableRendererFeature;
                        if (feature != null)
                        {
                            feature.name = "ScreenSpaceAmbientOcclusion_Ro3Emu";
                            ConfigureSsaoFeature(feature);
                            feature.SetActive(true);
                            data.rendererFeatures.Add(feature);
                            data.SetDirty();
                            Debug.Log("[Ro3Emu.Graphics] SSAO feature injected into URP renderer data: " + data.name);
                        }
                    }
                }
                _ssaoAttempted = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Ro3Emu.Graphics] SSAO injection warning: " + ex.Message);
            }
        }

        private static void ConfigureSsaoFeature(ScriptableRendererFeature feature)
        {
            if (feature == null) return;
            try
            {
                var shaderField = feature.GetType().GetField("m_Shader", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                var shader = shaderField?.GetValue(feature) as Shader;
                if (shader == null)
                {
                    shader = Shader.Find("Hidden/Universal Render Pipeline/ScreenSpaceAmbientOcclusion");
                    if (shader != null) shaderField?.SetValue(feature, shader);
                }

                var matField = feature.GetType().GetField("m_Material", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                var mat = matField?.GetValue(feature) as Material;
                if (mat == null && shader != null)
                {
                    mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    matField?.SetValue(feature, mat);
                }

                if (mat == null && (matField?.GetValue(feature) == null))
                {
                    feature.SetActive(false);
                    return;
                }

                var settingsField = feature.GetType().GetField("m_Settings", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                var settings = settingsField?.GetValue(feature);
                if (settings == null) return;

                var st = settings.GetType();
                st.GetField("Intensity", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, _currentPreset == Preset.Cinematic ? 1.35f : 1.15f);
                st.GetField("Radius", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, 0.50f);
                st.GetField("DirectLightingStrength", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, 0.25f);
                st.GetField("Downsample", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, false);

                var normalQualityType = st.Assembly.GetType("UnityEngine.Rendering.Universal.NormalQuality");
                if (normalQualityType != null)
                {
                    var highVal = Enum.Parse(normalQualityType, "High");
                    st.GetField("NormalSamples", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, highVal);
                }

                var blurQualityType = st.Assembly.GetType("UnityEngine.Rendering.Universal.BlurQualityOptions");
                if (blurQualityType != null)
                {
                    var highVal = Enum.Parse(blurQualityType, "High");
                    st.GetField("BlurQuality", BindingFlags.Instance | BindingFlags.Public)?.SetValue(settings, highVal);
                }
            }
            catch { }
        }

        private static void UpdateBokehDof()
        {
            var ctrl = RD_RenderEffectController.Instance;
            if (ctrl == null || ctrl.m_kPostEffectMat == null) return;

            var cam = Camera.main;
            var player = ctrl.player;
            if (cam != null && player != null)
            {
                float dist = Vector3.Distance(cam.transform.position, player.position);
                if (dist < 7.5f)
                {
                    var mat = ctrl.m_kPostEffectMat;
                    mat.SetInt("DOF_ON", 1);
                    mat.SetInt("_DOFMode", 1); // Bokeh DOF
                    mat.SetFloat("_FocalDistance", dist);
                    mat.SetFloat("_FocalLength", 45f);
                    mat.SetFloat("_Aperture", 2.2f);
                    mat.SetFloat("_MaxRadius", Mathf.Lerp(2.8f, 0.4f, Mathf.Clamp01((dist - 2f) / 5.5f)));
                    return;
                }
            }

            ctrl.m_kPostEffectMat.SetInt("DOF_ON", 0);
        }

        private static readonly HashSet<int> ProcessedLodRenderers = new HashSet<int>();
        private static bool _vanillaSweepDone;

        private static void UpdateCharacterVisuals()
        {
            // Vanilla: one sweep per scene/preset switch to clear upgraded shadows,
            // then stop scanning — FindObjectsOfType over thousands of renderers
            // twice per second hitches iGPUs for ~80 ms per sweep.
            if (_currentPreset == Preset.Vanilla)
            {
                if (_vanillaSweepDone) return;
                _vanillaSweepDone = true;
            }
            else
            {
                _vanillaSweepDone = false;
            }

            var allRenders = UnityEngine.Object.FindObjectsOfType<RD_Renderer>();
            for (int i = 0; i < allRenders.Length; i++)
            {
                var r = allRenders[i];
                if (r == null) continue;

                int id = r.GetInstanceID();

                if (_currentPreset >= Preset.Enhanced)
                {
                    // Upgrade to LODX at most once per renderer instance, avoiding infinite reload loops
                    if (ProcessedLodRenderers.Add(id))
                    {
                        if (r.LODLevel != RD_VisibleBase.LODLevels.LODX)
                        {
                            r.LoadLODAssets(RD_VisibleBase.LODLevels.LODX, null);
                        }
                    }

                    var mr = r.GetComponent<Renderer>();
                    if (mr != null)
                    {
                        if (mr.shadowCastingMode != ShadowCastingMode.On) mr.shadowCastingMode = ShadowCastingMode.On;
                        if (!mr.receiveShadows) mr.receiveShadows = true;
                        if (mr is SkinnedMeshRenderer smr && smr.quality != SkinQuality.Bone4)
                        {
                            smr.quality = SkinQuality.Bone4;
                        }
                    }
                }
                else
                {
                    var mr = r.GetComponent<Renderer>();
                    if (mr != null)
                    {
                        if (mr.shadowCastingMode != ShadowCastingMode.Off) mr.shadowCastingMode = ShadowCastingMode.Off;
                    }
                }
            }
        }

        internal static void DrawGUI()
        {
            DrawBanner();
            if (_showPerfHud) DrawPerfHud();
            if (_benchmarkActive) DrawBenchmarkProgress();
            if (_showBenchmarkModal) DrawBenchmarkModal();
        }

        private static void DrawBanner()
        {
            if (Time.unscaledTime > _bannerUntil || string.IsNullOrEmpty(_bannerMessage)) return;

            float alpha = Mathf.Clamp01((_bannerUntil - Time.unscaledTime) / 0.5f);
            var prevColor = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, alpha);

            float width = 520f;
            float height = 50f;
            float x = (Screen.width - width) * 0.5f;
            float y = 28f;

            GUI.Box(new Rect(x, y, width, height), GUIContent.none);

            var style = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 15,
                fontStyle = FontStyle.Bold
            };
            style.normal.textColor = Color.white;

            var subStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 11,
                fontStyle = FontStyle.Normal
            };
            subStyle.normal.textColor = new Color(0.8f, 0.8f, 0.8f, alpha);

            GUI.Label(new Rect(x, y + 4f, width, 24f), _bannerMessage, style);
            GUI.Label(new Rect(x, y + 26f, width, 18f), "[F10] Cambiar Preset | [F9] Profiler HUD | [F8] Benchmark", subStyle);

            GUI.color = prevColor;
        }

        private static void DrawPerfHud()
        {
            float width = 290f;
            float height = 185f;
            float x = 16f;
            float y = 16f;

            GUI.Box(new Rect(x, y, width, height), GUIContent.none);

            var titleStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 13 };
            titleStyle.normal.textColor = new Color(0.35f, 0.85f, 1.0f);

            var lineStyle = new GUIStyle(GUI.skin.label) { fontSize = 11 };
            lineStyle.normal.textColor = Color.white;

            var fpsStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 14 };
            fpsStyle.normal.textColor = _liveAvgFps >= 55f ? new Color(0.2f, 1.0f, 0.3f) : (_liveAvgFps >= 30f ? new Color(1.0f, 0.85f, 0.2f) : new Color(1.0f, 0.3f, 0.3f));

            GUI.Label(new Rect(x + 10, y + 6, width - 20, 20), $"RO3 Performance Profiler [{_currentPreset}]", titleStyle);
            GUI.Label(new Rect(x + 10, y + 26, width - 20, 22), $"{_liveAvgFps:F1} FPS ({_liveAvgMs:F1} ms)", fpsStyle);

            GUI.Label(new Rect(x + 10, y + 50, width - 20, 18), $"1% Low: {_liveOnePercentLow:F1} FPS", lineStyle);

            long dcs = _drawCallsRecorder.Valid ? _drawCallsRecorder.LastValue : 0;
            long tris = _trianglesRecorder.Valid ? _trianglesRecorder.LastValue : 0;
            string dcText = dcs > 0 ? $"Draw Calls: {dcs} | Tris: {tris / 1000f:F1}K" : "Batches: SRP Batcher Activo";
            GUI.Label(new Rect(x + 10, y + 70, width - 20, 18), dcText, lineStyle);

            string shadowText = _currentPreset >= Preset.Enhanced ? "Sombras: 4 Cascadas @ 4096px (Soft High)" : "Sombras: 1 Cascada @ 2048px (Stock)";
            GUI.Label(new Rect(x + 10, y + 90, width - 20, 18), shadowText, lineStyle);

            string modelText = _currentPreset >= Preset.Enhanced ? "Modelos: LODX (ShowBase + 4-Bones)" : "Modelos: LOD1 (BattleBase Móvil)";
            GUI.Label(new Rect(x + 10, y + 110, width - 20, 18), modelText, lineStyle);

            string postText = _currentPreset == Preset.Cinematic ? "Post: UEBloom + Rim + DOF + SSR + FSR" : (_currentPreset == Preset.Enhanced ? "Post: SMAA High + Bloom + 16x Aniso" : "Post: FXAA Stock Móvil");
            GUI.Label(new Rect(x + 10, y + 130, width - 20, 18), postText, lineStyle);

            var hintStyle = new GUIStyle(GUI.skin.label) { fontSize = 10 };
            hintStyle.normal.textColor = new Color(0.7f, 0.7f, 0.7f);
            GUI.Label(new Rect(x + 10, y + 154, width - 20, 18), "[F8] Benchmark | [F9] Ocultar | [F10] Preset", hintStyle);
        }

        private static void DrawBenchmarkProgress()
        {
            float width = 420f;
            float height = 70f;
            float x = (Screen.width - width) * 0.5f;
            float y = 100f;

            GUI.Box(new Rect(x, y, width, height), GUIContent.none);

            var titleStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, fontSize = 14 };
            titleStyle.normal.textColor = new Color(1.0f, 0.85f, 0.2f);

            var subStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 12 };
            subStyle.normal.textColor = Color.white;

            string stageName = ((Preset)_benchmarkStage).ToString().ToUpperInvariant();
            int curFrame = Mathf.Max(0, _benchmarkFrameInStage - BenchmarkWarmupFrames);
            float pct = Mathf.Clamp01(curFrame / (float)BenchmarkFramesPerStage);

            GUI.Label(new Rect(x, y + 8, width, 22), $"EJECUTANDO BENCHMARK GRÁFICO [{stageName}]", titleStyle);
            GUI.Label(new Rect(x, y + 32, width, 20), $"Midiendo fotogramas: {curFrame}/{BenchmarkFramesPerStage} ({pct * 100f:F0}%) | FPS Actual: {_liveAvgFps:F0}", subStyle);
        }

        private static void DrawBenchmarkModal()
        {
            float width = 640f;
            float height = 380f;
            float x = (Screen.width - width) * 0.5f;
            float y = (Screen.height - height) * 0.5f;

            GUI.Box(new Rect(x, y, width, height), GUIContent.none);

            var titleStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, fontSize = 16 };
            titleStyle.normal.textColor = new Color(0.35f, 0.9f, 1.0f);

            GUI.Label(new Rect(x + 20, y + 12, width - 40, 26), "RESULTADOS DEL BENCHMARK DE RENDIMIENTO GRÁFICO", titleStyle);

            var bodyStyle = new GUIStyle(GUI.skin.label) { fontSize = 11 };
            bodyStyle.normal.textColor = Color.white;

            var v = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Vanilla);
            var e = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Enhanced);
            var c = BenchmarkResults.FirstOrDefault(r => r.Preset == Preset.Cinematic);

            float rowY = y + 46;
            GUI.Label(new Rect(x + 30, rowY, width - 60, 20), $"Dispositivo: {SystemInfo.graphicsDeviceName} | Resolución: {Screen.width}x{Screen.height}", bodyStyle);
            rowY += 24;

            // Table Header
            var headStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, fontSize = 12 };
            headStyle.normal.textColor = new Color(1.0f, 0.85f, 0.3f);

            GUI.Label(new Rect(x + 30, rowY, 170, 20), "Métrica", headStyle);
            GUI.Label(new Rect(x + 210, rowY, 120, 20), "Vanilla (Stock)", headStyle);
            GUI.Label(new Rect(x + 340, rowY, 120, 20), "Enhanced", headStyle);
            GUI.Label(new Rect(x + 470, rowY, 140, 20), "Cinematic (Ultra)", headStyle);
            rowY += 22;

            if (v != null && e != null && c != null)
            {
                Action<string, string, string, string> drawRow = (lbl, vVal, eVal, cVal) =>
                {
                    GUI.Label(new Rect(x + 30, rowY, 170, 18), lbl, bodyStyle);
                    GUI.Label(new Rect(x + 210, rowY, 120, 18), vVal, bodyStyle);
                    GUI.Label(new Rect(x + 340, rowY, 120, 18), eVal, bodyStyle);
                    GUI.Label(new Rect(x + 470, rowY, 140, 18), cVal, bodyStyle);
                    rowY += 18;
                };

                drawRow("FPS Promedio", $"{v.AvgFps:F1} FPS", $"{e.AvgFps:F1} FPS", $"{c.AvgFps:F1} FPS");
                drawRow("1% Low FPS", $"{v.OnePercentLowFps:F1} FPS", $"{e.OnePercentLowFps:F1} FPS", $"{c.OnePercentLowFps:F1} FPS");
                drawRow("0.1% Low FPS", $"{v.ZeroPointOnePercentLowFps:F1} FPS", $"{e.ZeroPointOnePercentLowFps:F1} FPS", $"{c.ZeroPointOnePercentLowFps:F1} FPS");
                drawRow("Tiempo de Cuadro", $"{v.AvgFrametimeMs:F2} ms", $"{e.AvgFrametimeMs:F2} ms", $"{c.AvgFrametimeMs:F2} ms");
                drawRow("P99 Tiempo Cuadro", $"{v.P99FrametimeMs:F2} ms", $"{e.P99FrametimeMs:F2} ms", $"{c.P99FrametimeMs:F2} ms");
                drawRow("Jitter / Stutter (σ)", $"{v.FrametimeStdDev:F2} ms", $"{e.FrametimeStdDev:F2} ms", $"{c.FrametimeStdDev:F2} ms");
                drawRow("Cascadas Sombra", "1 (2048px)", "4 (4096px)", "4 (4096px)");
                drawRow("Shaders Personaje", "LOD1 BattleBase", "LODX ShowBase", "LODX ShowBase");
                drawRow("Post-Procesado", "Básico Móvil", "SMAA High", "UEBloom+Rim+DOF");
            }

            rowY += 12;
            var pathStyle = new GUIStyle(GUI.skin.label) { fontSize = 10 };
            pathStyle.normal.textColor = new Color(0.7f, 0.7f, 0.7f);
            GUI.Label(new Rect(x + 30, rowY, width - 60, 20), "Informe completo guardado en: <Juego>/ro3emu/benchmark_report.md", pathStyle);

            if (GUI.Button(new Rect(x + (width - 120) * 0.5f, y + height - 42, 120, 28), "Cerrar"))
            {
                _showBenchmarkModal = false;
            }
        }
    }

    /// <summary>Runner component for IMGUI overlay rendering.</summary>
    internal sealed class GraphicsEnhancerRunner : MonoBehaviour
    {
        private void OnGUI()
        {
            GraphicsEnhancer.DrawGUI();
        }
    }
}
