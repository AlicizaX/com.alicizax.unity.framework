using System;
using System.Diagnostics;
using System.Threading;
using Debug = UnityEngine.Debug;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频模块的检查与诊断：
    /// <list type="bullet">
    /// <item>检查类：<c>[Conditional("UNITY_EDITOR"), Conditional("UNITY_ASSERTIONS"), Conditional("UNITY_ENABLE_CHECKS")]</c></item>
    /// <item>诊断类：<c>[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]</c></item>
    /// </list>
    /// 正式构建中这些调用连同参数求值一起被移除；仅诊断使用的字段用相同条件的 <c>#if</c> 包裹，只出现在本文件。
    /// </summary>
    internal static class AudioDiagnostics
    {
#if UNITY_EDITOR || UNITY_ASSERTIONS || UNITY_ENABLE_CHECKS
        /// <summary>检查构建中非法参数触发断言并返回 <see cref="AudioPlayError.InvalidArgument"/>；正式构建夹到合法范围。</summary>
        internal const bool Checks = true;
#else
        internal const bool Checks = false;
#endif

        [Conditional("UNITY_EDITOR"), Conditional("UNITY_ASSERTIONS"), Conditional("UNITY_ENABLE_CHECKS")]
        internal static void AssertMainThread(int mainThreadId)
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThreadId)
            {
                throw new InvalidOperationException("Audio service must be used from the Unity main thread.");
            }
        }

        [Conditional("UNITY_EDITOR"), Conditional("UNITY_ASSERTIONS"), Conditional("UNITY_ENABLE_CHECKS")]
        internal static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                Debug.LogAssertion(message);
            }
        }

        /// <summary><see cref="AudioStreamBuffer"/> 未释放而进入终结器。在终结器线程上调用。</summary>
        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal static void ReportStreamLeak(int sampleRate)
        {
            Debug.LogWarning($"AudioStreamBuffer ({sampleRate} Hz) was finalized without Dispose(); its native ring buffer was released by the finalizer.");
        }
    }

    /// <summary>
    /// 每个 <see cref="AudioService"/> 的诊断状态：失败日志限频、原生调用计数、恢复计数。
    /// 字段只在诊断构建中存在，正式构建中调用处被 <c>[Conditional]</c> 移除。
    /// </summary>
    internal sealed class AudioDiagnosticsState
    {
        private const float FailureLogInterval = 1f;

#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
        private readonly float[] _lastFailureLog = CreateFailureLogTimes();
        private bool _realtimeFallbackWarned;

        /// <summary>读取 <c>AudioSource.isPlaying</c> 的次数。</summary>
        internal int IsPlayingQueries { get; private set; }

        /// <summary>写入 pitch、spatialBlend、rolloff、距离、priority 的次数。</summary>
        internal int PropertyWrites { get; private set; }

        /// <summary>恢复时重新调用 <c>Play()</c> 的次数。</summary>
        internal int RecoverPlays { get; private set; }

        /// <summary>限频后实际输出的失败日志条数。</summary>
        internal int FailureLogs { get; private set; }
#else
        internal int IsPlayingQueries => 0;
        internal int PropertyWrites => 0;
        internal int RecoverPlays => 0;
        internal int FailureLogs => 0;
#endif

        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void CountIsPlaying()
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            IsPlayingQueries++;
#endif
        }

        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void CountPropertyWrite()
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            PropertyWrites++;
#endif
        }

        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void CountRecoverPlay()
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            RecoverPlays++;
#endif
        }

        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void ResetCounters()
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            IsPlayingQueries = 0;
            PropertyWrites = 0;
            RecoverPlays = 0;
            FailureLogs = 0;
#endif
        }

        /// <summary>同一原因每秒最多输出一条。</summary>
        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void ReportPlayFailure(AudioPlayError error, AudioType type, float now)
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            int index = (int)error;
            if ((uint)index >= (uint)_lastFailureLog.Length || now - _lastFailureLog[index] < FailureLogInterval)
            {
                return;
            }

            _lastFailureLog[index] = now;
            FailureLogs++;
            Debug.LogWarning($"Audio TryPlay failed on bus {type}: {error}.");
#endif
        }

        /// <summary>Generator 实时代码标记了 Burst 却以托管方式执行。每个服务只警告一次。</summary>
        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void ReportRealtimeFallback()
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            if (_realtimeFallbackWarned)
            {
                return;
            }

            _realtimeFallbackWarned = true;
            Debug.LogWarning("Audio stream Generator realtime code is marked [BurstCompile] but runs as managed code. " +
                             "Check the Burst AOT toolchain for this platform, or define ALICIZAX_AUDIO_DISABLE_BURST to run it managed on purpose.");
#endif
        }

        /// <summary>声源总数超过 Real Voices 时给出提示，超出部分由 Unity 按优先级虚拟化。</summary>
        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void ReportVoiceBudget(int totalVoices, int realVoices)
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            if (realVoices > 0 && totalVoices > realVoices)
            {
                Debug.Log($"Audio voice budget: {totalVoices} pooled voices exceed {realVoices} Real Voices; Unity virtualizes the lowest-priority ones.");
            }
#endif
        }

        [Conditional("UNITY_EDITOR"), Conditional("ENABLE_PROFILER"), Conditional("UNITY_INCLUDE_INSTRUMENTATION")]
        internal void ReportOutputGate(bool suspended)
        {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
            Debug.Log(suspended
                ? "Audio output is suspended (dspTime is not advancing); one-shot sounds are rejected with OutputSuspended."
                : "Audio output resumed; recovering looping and stream voices.");
#endif
        }

#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
        private static float[] CreateFailureLogTimes()
        {
            float[] times = new float[32];
            for (int i = 0; i < times.Length; i++)
            {
                times[i] = float.NegativeInfinity;
            }

            return times;
        }
#endif
    }
}
