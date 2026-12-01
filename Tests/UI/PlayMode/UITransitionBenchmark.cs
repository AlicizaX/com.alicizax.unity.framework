#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using AlicizaX.UI.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using Unity.Profiling;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Profiling;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace AlicizaX.UI.Tests
{
    /// <summary>
    /// 转场驱动开销基准。帧窗口 = Update 开头 .. PreLateUpdate 末尾（含 UniTask Update/LastPreLateUpdate），
    /// 不含 Canvas 重建与渲染。计时轮关闭 Profiler；GC 轮开启 Profiler，按窗口内 GC.Alloc 样本求和。
    /// </summary>
    [Explicit("Benchmark"), Category("Benchmark")]
    public sealed class UITransitionBenchmark
    {
        private enum Mode
        {
            RawWrites,
            SeqParallel,
            SeqStaggered,
            PresetFadeScale,
        }

        private static readonly int[] Counts = { 10, 100, 500, 2000, 5000 };
        private const float Duration = 0.25f;
        private const string BeginTag = "TransitionBench.FrameBegin";
        private const string EndTag = "TransitionBench.FrameEnd";
        private const string StartTag = "TransitionBench.Start";
        private static readonly ProfilerMarker BeginMarker = new(BeginTag);
        private static readonly ProfilerMarker EndMarker = new(EndTag);
        private static readonly ProfilerMarker StartMarker = new(StartTag);

        private struct ProbeBegin { }
        private struct ProbeEnd { }

        private struct Timing
        {
            public int Frames;
            public double TotalMs;
            public double MaxMs;
            public double StartMs;
        }

        private struct Alloc
        {
            public int Frames;
            public long WindowBytes;
            public int WindowCount;
            public long StartBytes;
            public int StartCount;
        }

        private static readonly Stopwatch FrameClock = new();
        private static bool _recording;
        private static Timing _current;

        private static void OnBegin()
        {
            if (!_recording) return;
            BeginMarker.Begin();
            BeginMarker.End();
            FrameClock.Restart();
        }

        private static void OnEnd()
        {
            if (!_recording || !FrameClock.IsRunning) return;
            FrameClock.Stop();
            EndMarker.Begin();
            EndMarker.End();
            double ms = FrameClock.Elapsed.TotalMilliseconds;
            _current.Frames++;
            _current.TotalMs += ms;
            if (ms > _current.MaxMs) _current.MaxMs = ms;
        }

        private PlayerLoopSystem _originalLoop;

        private void InstallProbes()
        {
            _originalLoop = PlayerLoop.GetCurrentPlayerLoop();
            PlayerLoopSystem loop = _originalLoop;
            var root = (PlayerLoopSystem[])loop.subSystemList.Clone();
            for (int i = 0; i < root.Length; i++)
            {
                if (root[i].type == typeof(Update))
                {
                    var list = new List<PlayerLoopSystem>(root[i].subSystemList);
                    list.Insert(0, new PlayerLoopSystem { type = typeof(ProbeBegin), updateDelegate = OnBegin });
                    root[i].subSystemList = list.ToArray();
                }
                else if (root[i].type == typeof(PreLateUpdate))
                {
                    var list = new List<PlayerLoopSystem>(root[i].subSystemList);
                    list.Add(new PlayerLoopSystem { type = typeof(ProbeEnd), updateDelegate = OnEnd });
                    root[i].subSystemList = list.ToArray();
                }
            }
            loop.subSystemList = root;
            PlayerLoop.SetPlayerLoop(loop);
        }

        [UnityTest]
        public IEnumerator MeasureTransitions()
        {
            LogAssert.ignoreFailingMessages = true;
            bool enabled = ProfilerDriver.enabled, editor = ProfilerDriver.profileEditor;
            bool cpu = ProfilerDriver.IsAreaEnabled(ProfilerArea.CPU), memory = ProfilerDriver.IsAreaEnabled(ProfilerArea.Memory);
            int previousBudget = Profiler.maxUsedMemory;
            Profiler.maxUsedMemory = 256 * 1024 * 1024;
            ProfilerDriver.profileEditor = false;
            ProfilerDriver.SetAreaEnabled(ProfilerArea.CPU, true);
            ProfilerDriver.SetAreaEnabled(ProfilerArea.Memory, true);

            InstallProbes();
            var report = new StringBuilder();
            report.AppendLine("[TransitionBench] frame window = Update..PreLateUpdate; ms are net of idle baseline; GC bytes = raw profiler GC.Alloc");
            report.AppendLine("mode,N,frames,start_ms,avg_frame_ms,max_frame_ms,coldStart_B,coldPlay_B,warmStart_B,warmPlay_B,warmPlay_allocs");
            try
            {
                // 计时基线
                ProfilerDriver.enabled = false;
                yield return MeasureIdle(60);
                Timing idle = _current;
                double baseMs = idle.TotalMs / Math.Max(1, idle.Frames);

                // GC 列为窗口内原始 GC.Alloc 字节（含测试协程自身，实测为 0），不做基线扣除
                const double baseBytes = 0d;
                // 首次开启 Profiler 的那一轮采不到帧，先空转预热
                ProfilerDriver.enabled = true;
                for (int i = 0; i < 30; i++) yield return null;
                ProfilerDriver.enabled = false;
                report.AppendLine($"# idle baseline: {baseMs:F4} ms/frame ({idle.Frames} frames); code optimization: {UnityEditor.Compilation.CompilationPipeline.codeOptimization}");

                foreach (Mode mode in (Mode[])Enum.GetValues(typeof(Mode)))
                {
                    using var fixture = new UIFixture();
                    foreach (int count in Counts)
                    {
                        var nodes = new List<GameObject>(count);
                        var transitions = new IUITransition[count];
                        for (int i = 0; i < count; i++) transitions[i] = CreateNode(mode, nodes, fixture.Root.transform);
                        yield return null;
                        try
                        {
                            // cold：首次播放（池扩容 / JIT），只看 GC
                            Alloc cold = default;
                            ProfilerDriver.ClearAllFrames();
                            ProfilerDriver.enabled = true;
                            yield return null;
                            yield return PlayOnce(transitions);
                            yield return CollectAlloc(_current.Frames, a => cold = a);
                            yield return CloseAll(transitions);

                            // warm 计时：关 Profiler
                            ProfilerDriver.enabled = false;
                            yield return null;
                            yield return PlayOnce(transitions);
                            Timing warm = _current;
                            yield return CloseAll(transitions);

                            // warm GC
                            Alloc warmAlloc = default;
                            ProfilerDriver.ClearAllFrames();
                            ProfilerDriver.enabled = true;
                            yield return null;
                            yield return PlayOnce(transitions);
                            yield return CollectAlloc(_current.Frames, a => warmAlloc = a);
                            yield return CloseAll(transitions);

                            double netAvg = warm.TotalMs / Math.Max(1, warm.Frames) - baseMs;
                            double coldPlay = cold.WindowBytes - baseBytes * cold.Frames;
                            double warmPlay = warmAlloc.WindowBytes - baseBytes * warmAlloc.Frames;
                            string line = $"{mode},{count},{warm.Frames},{warm.StartMs:F3},{netAvg:F4},{warm.MaxMs:F3}," +
                                $"{cold.StartBytes},{coldPlay:F0},{warmAlloc.StartBytes},{warmPlay:F0},{warmAlloc.WindowCount}";
                            report.AppendLine(line);
                            Debug.Log("[TransitionBench] " + line);
                        }
                        finally
                        {
                            foreach (GameObject node in nodes) Object.DestroyImmediate(node);
                        }
                        yield return null;
                    }
                }
            }
            finally
            {
                _recording = false;
                PlayerLoop.SetPlayerLoop(_originalLoop);
                LogAssert.ignoreFailingMessages = false;
                ProfilerDriver.enabled = false;
                ProfilerDriver.ClearAllFrames();
                ProfilerDriver.enabled = enabled;
                ProfilerDriver.profileEditor = editor;
                ProfilerDriver.SetAreaEnabled(ProfilerArea.CPU, cpu);
                ProfilerDriver.SetAreaEnabled(ProfilerArea.Memory, memory);
                Profiler.maxUsedMemory = previousBudget;
            }

            Debug.Log(report.ToString());
            TestContext.WriteLine(report.ToString());
        }

        private static IEnumerator MeasureIdle(int frames)
        {
            _current = default;
            _recording = true;
            for (int i = 0; i < frames; i++) yield return null;
            _recording = false;
        }

        private static IEnumerator CloseAll(IUITransition[] transitions)
        {
            for (int i = 0; i < transitions.Length; i++) transitions[i].Close(true).GetAwaiter().GetResult();
            yield return null;
        }

        private static IEnumerator PlayOnce(IUITransition[] transitions)
        {
            var tasks = new UniTask[transitions.Length];
            var burst = Stopwatch.StartNew();
            StartMarker.Begin();
            for (int i = 0; i < transitions.Length; i++) tasks[i] = transitions[i].Open(false);
            StartMarker.End();
            burst.Stop();

            var awaiter = UniTask.WhenAll(tasks).GetAwaiter();
            _current = default;
            _current.StartMs = burst.Elapsed.TotalMilliseconds;
            // 计入本帧剩余部分（首个 LastPreLateUpdate tick）
            _recording = true;
            BeginMarker.Begin();
            BeginMarker.End();
            FrameClock.Restart();

            float deadline = Time.realtimeSinceStartup + 15f;
            while (!awaiter.IsCompleted && Time.realtimeSinceStartup < deadline) yield return null;
            _recording = false;
            FrameClock.Stop();
            Assert.That(awaiter.IsCompleted, Is.True, "Transitions did not finish in time.");
            awaiter.GetResult();
        }

        private static IEnumerator CollectAlloc(int expectedFrames, Action<Alloc> done)
        {
            Alloc result = default;
            float deadline = Time.realtimeSinceStartup + 5f;
            while (Time.realtimeSinceStartup < deadline)
            {
                yield return null;
                result = Analyze();
                if (result.Frames >= expectedFrames) break;
            }
            if (result.Frames < expectedFrames)
                Debug.LogWarning($"[TransitionBench] profiler captured {result.Frames}/{expectedFrames} frames");
            ProfilerDriver.enabled = false;
            done(result);
        }

        private static Alloc Analyze()
        {
            var result = new Alloc();
            for (int frame = ProfilerDriver.firstFrameIndex; frame >= 0 && frame <= ProfilerDriver.lastFrameIndex; frame++)
            {
                using var data = ProfilerDriver.GetRawFrameDataView(frame, 0);
                if (!data.valid) continue;
                int begin = data.GetMarkerId(BeginTag), end = data.GetMarkerId(EndTag);
                int start = data.GetMarkerId(StartTag), gc = data.GetMarkerId("GC.Alloc");
                bool inWindow = false;
                long pendingBytes = 0;
                int pendingCount = 0;
                for (int i = 0; i < data.sampleCount; i++)
                {
                    int id = data.GetSampleMarkerId(i);
                    if (id == start)
                    {
                        int last = i + data.GetSampleChildrenCountRecursive(i);
                        for (int child = i + 1; child <= last; child++)
                        {
                            if (data.GetSampleMarkerId(child) != gc) continue;
                            result.StartBytes += data.GetSampleMetadataAsLong(child, 0);
                            result.StartCount++;
                        }
                        i = last;
                    }
                    else if (id == begin)
                    {
                        inWindow = true;
                        pendingBytes = 0;
                        pendingCount = 0;
                    }
                    else if (id == gc && inWindow)
                    {
                        pendingBytes += data.GetSampleMetadataAsLong(i, 0);
                        pendingCount++;
                    }
                    else if (id == end && inWindow)
                    {
                        inWindow = false;
                        result.Frames++;
                        result.WindowBytes += pendingBytes;
                        result.WindowCount += pendingCount;
                    }
                }
            }
            return result;
        }

        private static IUITransition CreateNode(Mode mode, List<GameObject> nodes, Transform parent)
        {
            var node = new GameObject("BenchNode", typeof(RectTransform), typeof(CanvasGroup));
            node.transform.SetParent(parent, false);
            nodes.Add(node);
            var group = node.GetComponent<CanvasGroup>();
            if (mode == Mode.RawWrites)
            {
                var raw = new RawTransition(node.transform, group);
                raw.Close(true).GetAwaiter().GetResult();
                return raw;
            }
            if (mode == Mode.PresetFadeScale)
            {
                var preset = node.AddComponent<UIPresetTransition>();
                UIFixture.ConfigurePreset(preset, UITransitionPreset.FadeScale, Duration);
                preset.Close(true).GetAwaiter().GetResult();
                return preset;
            }

            var sequence = node.AddComponent<UISequenceTransition>();
            bool staggered = mode == Mode.SeqStaggered;
            List<UISequenceClip> open = sequence.GetClips(true);
            open.Add(new UISequenceClip
            {
                target = node.transform,
                start = 0f,
                duration = Duration,
                ease = UITransitionEase.OutCubic,
                action = new UISequenceScaleAction
                {
                    fromMode = UISequenceStartValue.Value,
                    fromValue = new Vector4(0.94f, 0.94f, 0.94f, 0f),
                    toMode = UISequenceEndValue.Original,
                },
            });
            open.Add(new UISequenceClip
            {
                target = group,
                start = staggered ? 0.05f : 0f,
                duration = staggered ? Duration - 0.05f : Duration,
                ease = UITransitionEase.OutCubic,
                action = new UISequenceCanvasGroupAlphaAction
                {
                    fromMode = UISequenceStartValue.Value,
                    fromValue = Vector4.zero,
                    toMode = UISequenceEndValue.Original,
                },
            });
            List<UISequenceClip> close = sequence.GetClips(false);
            close.Add(new UISequenceClip
            {
                target = node.transform,
                duration = Duration,
                ease = UITransitionEase.InCubic,
                action = new UISequenceScaleAction
                {
                    toMode = UISequenceEndValue.Value,
                    toValue = new Vector4(0.94f, 0.94f, 0.94f, 0f),
                },
            });
            close.Add(new UISequenceClip
            {
                target = group,
                duration = Duration,
                ease = UITransitionEase.InCubic,
                action = new UISequenceCanvasGroupAlphaAction
                {
                    toMode = UISequenceEndValue.Value,
                    toValue = Vector4.zero,
                },
            });
            sequence.Close(true).GetAwaiter().GetResult();
            return sequence;
        }

        /// <summary>
        /// 下限参照：一个全局 LastPreLateUpdate 循环，只做 OutCubic 插值 + localScale / alpha 原生写入，无任何时间线逻辑。
        /// </summary>
        private sealed class RawTransition : IUITransition
        {
            private static readonly List<RawTransition> Active = new();
            private static readonly Action TickAction = Tick;
            private static bool _scheduled;

            private readonly Transform _transform;
            private readonly CanvasGroup _group;
            private readonly Vector3 _openScale;
            private AutoResetUniTaskCompletionSource _completion;
            private double _started;

            internal RawTransition(Transform transform, CanvasGroup group)
            {
                _transform = transform;
                _group = group;
                _openScale = transform.localScale;
            }

            public UniTask Open(bool snap)
            {
                _started = Time.unscaledTimeAsDouble;
                _transform.localScale = _openScale * 0.94f;
                _group.alpha = 0f;
                _completion = AutoResetUniTaskCompletionSource.Create();
                Active.Add(this);
                if (!_scheduled)
                {
                    _scheduled = true;
                    PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
                }
                return _completion.Task;
            }

            public UniTask Close(bool snap)
            {
                _transform.localScale = _openScale * 0.94f;
                _group.alpha = 0f;
                return UniTask.CompletedTask;
            }

            private static void Tick()
            {
                double now = Time.unscaledTimeAsDouble;
                int remaining = 0;
                for (int i = 0; i < Active.Count; i++)
                {
                    RawTransition item = Active[i];
                    float t = Mathf.Min(1f, (float)(now - item._started) / Duration);
                    float inv = 1f - t;
                    float eased = 1f - inv * inv * inv;
                    float scale = 0.94f + 0.06f * eased;
                    item._transform.localScale = item._openScale * scale;
                    item._group.alpha = eased;
                    if (t < 1f)
                    {
                        Active[remaining++] = item;
                        continue;
                    }
                    item._completion.TrySetResult();
                }
                Active.RemoveRange(remaining, Active.Count - remaining);
                _scheduled = Active.Count > 0;
                if (_scheduled) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
            }
        }
    }
}
#endif
