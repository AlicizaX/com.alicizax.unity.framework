#if ALICIZAX_BURST || ALICIZAX_BURST_BUILTIN
#define ALICIZAX_AUDIO_TEST_BURST
#endif
using System;
using System.Diagnostics;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Debug = UnityEngine.Debug;
#if ALICIZAX_AUDIO_TEST_BURST
using System.Runtime.InteropServices;
using AOT;
using Unity.Burst;
#endif

namespace AlicizaX.Audio.Tests
{
    /// <summary>
    /// AT-F3：一次流回调的耗时。1024 帧、立体声、16k→48k 线性插值，取中位数写入基线。
    /// 托管路径直接调用 <see cref="AudioRing"/>；有 Burst 时再经 Burst 函数指针调用同一份 <see cref="AudioRing"/>。
    /// 两条路径都必须低于一个缓冲周期的 1%。
    /// </summary>
    [Category("Benchmark")]
    public sealed unsafe class AudioStreamCallbackBenchmarkTests
    {
        private const int Frames = 1024;
        private const int Channels = 2;
        private const int SourceRate = 16000;
        private const int OutputRate = 48000;
        private const int Samples = 25;
        private const int CallsPerSample = 200;
        private const int WarmupCalls = 500;
        private const double BudgetShare = 0.01;

        /// <summary>一次计时内消耗的源帧数，再留一点余量，保证计时中不欠载。</summary>
        private const int SourceFramesPerSample = CallsPerSample * Frames / (OutputRate / SourceRate) + 64;

        private const int RingCapacity = 1 << 17;

        private static double BufferPeriodMicros => Frames * 1e6 / OutputRate;

        /// <summary>与后端回调相同的一次处理：按输出采样率渲染单声道块，再铺到每个声道。</summary>
        internal static void Callback(AudioRingHeader* ring, float* scratch, float* output, int frames, int channels, int outputRate)
        {
            AudioRing.Render(ring, scratch, frames, outputRate);
            for (int frame = 0, i = 0; frame < frames; frame++)
            {
                float sample = scratch[frame];
                for (int c = 0; c < channels; c++, i++)
                {
                    output[i] = sample;
                }
            }
        }

        private sealed class Bench : IDisposable
        {
            internal readonly AudioRingHeader* Ring;
            internal readonly float* Scratch;
            internal readonly float* Output;
            private readonly float* _source;

            internal Bench()
            {
                Ring = AudioRing.Create(SourceRate, RingCapacity, 0, RingCapacity - 1);
                Scratch = Alloc(Frames);
                Output = Alloc(Frames * Channels);
                _source = Alloc(SourceFramesPerSample);
                for (int i = 0; i < SourceFramesPerSample; i++)
                {
                    _source[i] = (float)Math.Sin(i * 0.05);
                }
            }

            /// <summary>补满一轮计时要用的源数据，在计时之外进行。</summary>
            internal void Refill()
            {
                int missing = SourceFramesPerSample - AudioRing.BufferedFrames(Ring);
                if (missing > 0)
                {
                    Assert.That(AudioRing.Write(Ring, _source, missing), Is.EqualTo(missing));
                }
            }

            public void Dispose()
            {
                AudioRing.Release(Ring);
                UnsafeUtility.Free(Scratch, Allocator.Persistent);
                UnsafeUtility.Free(Output, Allocator.Persistent);
                UnsafeUtility.Free(_source, Allocator.Persistent);
            }

            private static float* Alloc(int count)
            {
                var data = (float*)UnsafeUtility.Malloc((long)count * sizeof(float), 64, Allocator.Persistent);
                UnsafeUtility.MemClear(data, (long)count * sizeof(float));
                return data;
            }
        }

        private delegate void Runner(Bench bench);

        private static double MedianMicros(string name, Bench bench, Runner call)
        {
            for (int i = 0; i < WarmupCalls; i++)
            {
                if (i % CallsPerSample == 0) bench.Refill();
                call(bench);
            }

            var samples = new double[Samples];
            for (int s = 0; s < Samples; s++)
            {
                bench.Refill();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < CallsPerSample; i++)
                {
                    call(bench);
                }

                long elapsed = Stopwatch.GetTimestamp() - start;
                samples[s] = elapsed * 1e6 / Stopwatch.Frequency / CallsPerSample;
            }

            Assert.That(bench.Ring->Underruns, Is.Zero, "计时过程中欠载，测到的不是完整的一次处理");
            Array.Sort(samples);
            double median = samples[Samples / 2];
            double p90 = samples[Samples * 9 / 10];
            double share = median / BufferPeriodMicros;
            Debug.Log($"AUDIOBENCH,{name},median-us,{median:F3},p90-us,{p90:F3},budget-share-%,{share * 100:F4}");
            Assert.That(share, Is.LessThan(BudgetShare), $"{name} 超过缓冲周期的 1%（{BufferPeriodMicros:F0} µs）");
            return median;
        }

        [Test]
        public void ManagedCallbackStaysUnderOnePercentOfTheBufferPeriod()
        {
            using var bench = new Bench();
            MedianMicros("stream-callback-managed-1024x2-16k-48k", bench,
                b => Callback(b.Ring, b.Scratch, b.Output, Frames, Channels, OutputRate));
        }

#if ALICIZAX_AUDIO_TEST_BURST
        [Test]
        public void BurstCallbackStaysUnderOnePercentOfTheBufferPeriodAndMatchesManagedOutput()
        {
            if (!BurstCompiler.IsEnabled)
            {
                Assert.Ignore("编辑器里关闭了 Burst 编译，Burst 路径无从测量");
            }

            // 委托只取一次：计时里只剩托管到原生的一次跳转，不含每次取委托的开销
            StreamCallbackKernels.CallbackDelegate kernel = StreamCallbackKernels.Compile().Invoke;
            Assert.That(StreamCallbackKernels.IsBurstCompiled(), Is.True, "函数指针执行的是托管代码而不是 Burst 编译结果");

            using (var managed = new Bench())
            using (var burst = new Bench())
            {
                managed.Refill();
                burst.Refill();
                Callback(managed.Ring, managed.Scratch, managed.Output, Frames, Channels, OutputRate);
                kernel(burst.Ring, burst.Scratch, burst.Output, Frames, Channels, OutputRate);
                float maxDiff = 0f;
                for (int i = 0; i < Frames * Channels; i++)
                {
                    maxDiff = Math.Max(maxDiff, Math.Abs(managed.Output[i] - burst.Output[i]));
                }

                Assert.That(maxDiff, Is.LessThan(1e-5f), "Burst 与托管路径的输出不一致");
            }

            using var bench = new Bench();
            MedianMicros("stream-callback-burst-1024x2-16k-48k", bench,
                b => kernel(b.Ring, b.Scratch, b.Output, Frames, Channels, OutputRate));
        }
#endif
    }

#if ALICIZAX_AUDIO_TEST_BURST
    /// <summary>AT-F3 的 Burst 路径。函数指针委托必须显式标注 Cdecl（Burst 2.0 不再自动补，X-4）。</summary>
    [BurstCompile]
    internal static unsafe class StreamCallbackKernels
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void CallbackDelegate(AudioRingHeader* ring, float* scratch, float* output, int frames, int channels, int outputRate);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ProbeDelegate();

        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(CallbackDelegate))]
        internal static void Callback(AudioRingHeader* ring, float* scratch, float* output, int frames, int channels, int outputRate)
        {
            AudioStreamCallbackBenchmarkTests.Callback(ring, scratch, output, frames, channels, outputRate);
        }

        /// <summary>返回 1 表示执行的是 Burst 编译结果（[BurstDiscard] 调用已被移除）。</summary>
        [BurstCompile(CompileSynchronously = true)]
        [MonoPInvokeCallback(typeof(ProbeDelegate))]
        internal static int Probe()
        {
            bool managed = false;
            MarkManaged(ref managed);
            return managed ? 0 : 1;
        }

        [BurstDiscard]
        private static void MarkManaged(ref bool managed) => managed = true;

        internal static FunctionPointer<CallbackDelegate> Compile() => BurstCompiler.CompileFunctionPointer<CallbackDelegate>(Callback);

        internal static bool IsBurstCompiled() => BurstCompiler.CompileFunctionPointer<ProbeDelegate>(Probe).Invoke() == 1;
    }
#endif
}
