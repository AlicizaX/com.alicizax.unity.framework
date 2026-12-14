using System;
using System.Runtime.CompilerServices;
using System.Threading;
using AlicizaX.Audio.Runtime;
using NUnit.Framework;
using UnityEngine;

namespace AlicizaX.Audio.Tests
{
    /// <summary>
    /// 流核心的确定性测试：直接驱动 <see cref="AudioRing"/>、<see cref="AudioResampler"/> 与 <see cref="AudioStreamHandoff"/>，
    /// 不依赖音频设备，所有后端共用。
    /// </summary>
    public sealed unsafe class AudioStreamCoreTests
    {
        private static float[] Sequence(int count, int first)
        {
            var values = new float[count];
            for (int i = 0; i < count; i++) values[i] = first + i;
            return values;
        }

        private static float[] Filled(int count, float value)
        {
            var values = new float[count];
            Array.Fill(values, value);
            return values;
        }

        private static int Write(AudioRingHeader* ring, float[] samples)
        {
            fixed (float* source = samples) return AudioRing.Write(ring, source, samples.Length);
        }

        private static bool Render(AudioRingHeader* ring, float[] output, int outputRate)
        {
            fixed (float* destination = output) return AudioRing.Render(ring, destination, output.Length, outputRate);
        }

        [Test]
        public void FullRingDropsTheNewestAndExcessLatencyDropsTheOldest()
        {
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            try
            {
                Assert.That(Write(ring, Sequence(2048, 1)), Is.EqualTo(1024), "the producer never moves the read index");
                Assert.That(ring->DroppedNewest, Is.EqualTo(1024));
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(1024));

                var output = new float[64];
                Assert.That(Render(ring, output, 48000), Is.False);
                Assert.That(ring->DroppedOldest, Is.EqualTo(1024 - 128), "the consumer skips back to the prebuffer target");
                Assert.That(output[0], Is.EqualTo(897f));
                Assert.That(output[63], Is.EqualTo(960f));
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(64));
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test]
        public void ConsumerThatFallsBehindCatchesUpToTheLatencyCapAfterOneRender()
        {
            using var buffer = new AudioStreamBuffer(16000, capacityMs: 500, prebufferMs: 40, maxLatencyMs: 200);
            // 消费者停了 400ms，生产者照常写入
            Assert.That(buffer.Write(Filled(6400, 0.5f)), Is.EqualTo(6400));
            Assert.That(buffer.BufferedMs, Is.GreaterThan(200f));
            var output = new float[256];
            Render(buffer.Ring, output, 16000);
            Assert.That(buffer.BufferedMs, Is.LessThanOrEqualTo(200f));
            Assert.That(output, Has.All.EqualTo(0.5f));
        }

        [Test]
        public void PrebufferGatesTheStartAndEveryUnderrunRearmsIt()
        {
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            var output = new float[64];
            try
            {
                Write(ring, Sequence(100, 1));
                Assert.That(Render(ring, output, 48000), Is.False);
                Assert.That(output, Has.All.Zero, "below the prebuffer nothing is played");
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(100), "and nothing is consumed");

                Write(ring, Sequence(28, 101));
                Render(ring, output, 48000);
                Assert.That(output[0], Is.EqualTo(1f));
                Assert.That(output[63], Is.EqualTo(64f));
                Render(ring, output, 48000);
                Assert.That(output[63], Is.EqualTo(128f));

                Render(ring, output, 48000);
                Assert.That(output, Has.All.Zero);
                Assert.That(ring->Underruns, Is.EqualTo(1));
                Assert.That(ring->Primed, Is.Zero, "an underrun rearms the prebuffer");

                Write(ring, Sequence(64, 129));
                Render(ring, output, 48000);
                Assert.That(output, Has.All.Zero);
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(64));
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test]
        public void CompletedRingPlaysOutBelowThePrebufferThenDrains()
        {
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            var output = new float[64];
            try
            {
                Write(ring, Sequence(100, 1));
                AudioRing.Complete(ring);
                Assert.That(Write(ring, Sequence(10, 500)), Is.Zero, "no data after Complete");

                Assert.That(Render(ring, output, 48000), Is.False);
                Assert.That(output[0], Is.EqualTo(1f));

                Assert.That(Render(ring, output, 48000), Is.True);
                Assert.That(output[35], Is.EqualTo(100f));
                Assert.That(output[36], Is.Zero);
                Assert.That(AudioRing.HasFlag(ring, AudioRing.Drained), Is.True);
                Assert.That(ring->Underruns, Is.Zero, "running dry after Complete is the end, not an underrun");
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test, Timeout(60000)]
        public void ProducerAndConsumerThreadsKeepTheSequenceContinuousOverTenMillionSamples()
        {
            const int total = 10_000_000; // float 能精确表示 2^24 以内的整数
            var ring = AudioRing.Create(48000, 65536, 256, 65535);
            IntPtr handle = (IntPtr)ring;
            Exception failure = null;
            var producer = new Thread(() =>
            {
                try
                {
                    var r = (AudioRingHeader*)handle;
                    var chunk = new float[512];
                    int next = 1;
                    fixed (float* source = chunk)
                    {
                        while (next <= total)
                        {
                            int count = Math.Min(chunk.Length, total - next + 1);
                            // 积压控制在延迟上限以内，只验证连续性，不涉及丢弃策略
                            if (AudioRing.BufferedFrames(r) + count > 32768)
                            {
                                Thread.Yield();
                                continue;
                            }

                            for (int i = 0; i < count; i++) source[i] = next + i;
                            next += AudioRing.Write(r, source, count);
                        }
                    }

                    AudioRing.Complete(r);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            }) { IsBackground = true };

            int last = 0;
            int gaps = 0;
            producer.Start();
            try
            {
                var output = new float[256];
                fixed (float* destination = output)
                {
                    while (true)
                    {
                        bool ended = AudioRing.Render(ring, destination, output.Length, 48000);
                        bool any = false;
                        for (int i = 0; i < output.Length; i++)
                        {
                            float value = destination[i];
                            if (value == 0f) continue; // 预缓冲或欠载时补的静音
                            any = true;
                            if ((int)value != last + 1) gaps++;
                            last = (int)value;
                        }

                        if (ended) break;
                        if (!any) Thread.Yield();
                    }
                }
            }
            finally
            {
                producer.Join(10000);
                AudioRing.Release(ring);
            }

            Assert.That(failure, Is.Null);
            Assert.That(gaps, Is.Zero);
            Assert.That(last, Is.EqualTo(total));
        }

        [TestCase(16000)]
        [TestCase(24000)]
        public void LinearResamplingStaysWithinTheInterpolationErrorBound(int sourceRate)
        {
            const int outputRate = 48000;
            const double frequency = 1000d;
            int inputFrames = sourceRate / 10;
            var ring = AudioRing.Create(sourceRate, inputFrames * 2, 0, inputFrames * 2 - 1);
            try
            {
                var input = new float[inputFrames];
                for (int i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(2d * Math.PI * frequency * i / sourceRate);
                Assert.That(Write(ring, input), Is.EqualTo(inputFrames));

                double step = (double)sourceRate / outputRate;
                int outputFrames = (inputFrames - 2) * outputRate / sourceRate;
                var output = new float[outputFrames];
                // 分块渲染，相位必须跨回调连续
                fixed (float* destination = output)
                {
                    for (int offset = 0; offset < outputFrames; offset += 256)
                    {
                        int count = Math.Min(256, outputFrames - offset);
                        Assert.That(AudioRing.Render(ring, destination + offset, count, outputRate), Is.False);
                    }
                }

                // 第 n 个输出样本位于源位置 n·step - 1（插值器固有一个样本的延迟）；开头一段在补零与首个样本之间，跳过
                double bound = Math.Pow(2d * Math.PI * frequency / sourceRate, 2d) / 8d + 1e-4;
                double maxError = 0d;
                for (int n = outputRate / sourceRate; n < outputFrames; n++)
                {
                    double expected = Math.Sin(2d * Math.PI * frequency * (n * step - 1d) / sourceRate);
                    maxError = Math.Max(maxError, Math.Abs(output[n] - expected));
                }

                TestContext.WriteLine($"RESAMPLE,{sourceRate},{maxError:E3},{bound:E3}");
                Assert.That(maxError, Is.LessThanOrEqualTo(bound));
                Assert.That(ring->Underruns, Is.Zero);
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        private sealed class GuardedReader : IAudioStream
        {
            public int Allowed;
            public int Reads;
            public int Violations;

            public bool Read(Span<float> samples, int sampleRate)
            {
                Interlocked.Increment(ref Reads);
                if (Volatile.Read(ref Allowed) == 0) Interlocked.Increment(ref Violations);
                samples.Fill(1f);
                return true;
            }
        }

        [Test, Timeout(120000)]
        public void DetachNeverLetsANewReadStartAfterItReturns()
        {
            var handoff = new AudioStreamHandoff();
            var reader = new GuardedReader();
            bool stop = false;
            var audio = new Thread(() =>
            {
                var data = new float[32];
                while (!Volatile.Read(ref stop)) handoff.Process(data, 1);
            }) { IsBackground = true };
            audio.Start();
            int detachedDuringRead = 0;
            try
            {
                for (int i = 0; i < 100_000; i++)
                {
                    Volatile.Write(ref reader.Allowed, 1);
                    handoff.Attach(reader);
                    if ((i & 7) == 0) Thread.SpinWait(64);
                    if (handoff.Detach(out int seq))
                    {
                        // 仍有一次读取在进行：等它结束，之后的读取必须看到已断开
                        detachedDuringRead++;
                        var spin = new SpinWait();
                        while (!handoff.HasReadEnded(seq)) spin.SpinOnce();
                    }

                    Volatile.Write(ref reader.Allowed, 0);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
                audio.Join(5000);
            }

            TestContext.WriteLine($"DEKKER,reads={reader.Reads},detachedDuringRead={detachedDuringRead}");
            Assert.That(reader.Reads, Is.GreaterThan(0), "the audio thread really overlapped with Attach/Detach");
            Assert.That(reader.Violations, Is.Zero);
        }

        private sealed class LockingReader : IAudioStream
        {
            public readonly object Gate = new object();
            public readonly ManualResetEventSlim Held = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim();

            public bool Read(Span<float> samples, int sampleRate)
            {
                if (Held.IsSet)
                {
                    Entered.Set();
                    lock (Gate)
                    {
                    }
                }

                samples.Clear();
                return true;
            }
        }

        [Test, Timeout(30000)]
        public void StoppingWhileTheReaderWaitsOnALockTheCallerHoldsDoesNotDeadlock()
        {
            var handoff = new AudioStreamHandoff();
            var reader = new LockingReader();
            handoff.Attach(reader);
            bool stop = false;
            var audio = new Thread(() =>
            {
                var data = new float[32];
                while (!Volatile.Read(ref stop)) handoff.Process(data, 1);
            }) { IsBackground = true };

            bool reading = false;
            int seq = 0;
            var caller = new Thread(() =>
            {
                lock (reader.Gate)
                {
                    reader.Held.Set();
                    reader.Entered.Wait();
                    // 音频线程此刻正在 Read 中等待这把锁
                    reading = handoff.Detach(out seq);
                }
            }) { IsBackground = true };

            audio.Start();
            caller.Start();
            bool returned = caller.Join(2000);
            try
            {
                Assert.That(returned, Is.True, "Stop must never wait for the audio thread.");
                Assert.That(reading, Is.True, "the read was in progress when Detach returned");
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (!handoff.HasReadEnded(seq) && DateTime.UtcNow < deadline) Thread.Yield();
                Assert.That(handoff.HasReadEnded(seq), Is.True, "the deferred release can complete once the lock is free");
            }
            finally
            {
                Volatile.Write(ref stop, true);
                audio.Join(5000);
            }
        }

        [Test]
        public void DetachedHandoffOutputsSilenceOnBothConsumerPaths()
        {
            var ring = AudioRing.Create(48000, 1024, 0, 512);
            try
            {
                Write(ring, Filled(512, 0.5f));
                var handoff = new AudioStreamHandoff { OutputRate = 48000 };
                handoff.Attach(ring);
                var carrier = Filled(128, 1f);
                handoff.Process(carrier, 2);
                Assert.That(carrier, Has.All.EqualTo(0.5f));

                Assert.That(handoff.Detach(out _), Is.False);
                carrier = Filled(128, 1f);
                handoff.Process(carrier, 2);
                Assert.That(carrier, Has.All.Zero, "no carrier leaks through after Detach (no click)");

                var rendered = Filled(64, 1f);
                fixed (float* destination = rendered) handoff.Render(destination, rendered.Length);
                Assert.That(rendered, Has.All.Zero);
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test]
        public void ConsumerReferenceKeepsTheRingAliveAfterTheBufferIsDisposed()
        {
            var buffer = new AudioStreamBuffer(48000, prebufferMs: 0);
            buffer.Write(Filled(256, 0.25f));
            AudioRingHeader* ring = buffer.Ring;
            Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
            AudioRing.Retain(ring); // 端口 Attach 时持有的引用
            Assert.That(ring->RefCount, Is.EqualTo(2));

            buffer.Dispose();
            buffer.Dispose();
            Assert.That(buffer.IsDisposed, Is.True);
            Assert.That(buffer.BufferedFrames, Is.Zero);
            Assert.Throws<ObjectDisposedException>(() => buffer.Write(new float[1]));
            Assert.Throws<ObjectDisposedException>(() => buffer.Complete());
            Assert.That(ring->RefCount, Is.EqualTo(1), "the playing voice still owns the memory");

            var output = new float[64];
            Render(ring, output, 48000);
            Assert.That(output, Has.All.EqualTo(0.25f));
            AudioRing.ReleaseConsumerAndRef(ring);
        }

        [Test]
        public void ForgottenBufferIsReleasedByTheFinalizerWithALeakWarning()
        {
            int warnings = 0;
            void OnLog(string message, string stackTrace, LogType type)
            {
                if (type == LogType.Warning && message.Contains("finalized without Dispose")) Interlocked.Increment(ref warnings);
            }

            Application.logMessageReceivedThreaded += OnLog;
            try
            {
                for (int attempt = 0; attempt < 10 && Volatile.Read(ref warnings) == 0; attempt++)
                {
                    Abandon(8);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
            }
            finally
            {
                Application.logMessageReceivedThreaded -= OnLog;
            }

            Assert.That(Volatile.Read(ref warnings), Is.GreaterThan(0));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Abandon(int count)
        {
            for (int i = 0; i < count; i++) new AudioStreamBuffer(16000).Write(new float[16]);
        }

        private sealed class EndingReader : IAudioStream
        {
            public bool Read(Span<float> samples, int sampleRate) => false;
        }

        [Test]
        public void DetachReleasesTheEndedReaderSoTheStreamCanBeCollected()
        {
            var handoff = new AudioStreamHandoff { OutputRate = 48000 };
            WeakReference reader = PlayUntilEnded(handoff);
            Assert.That(handoff.Detach(out _), Is.False);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(reader.IsAlive, Is.False, "pooled voices must not keep an ended stream alive");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference PlayUntilEnded(AudioStreamHandoff handoff)
        {
            var reader = new EndingReader();
            handoff.Attach(reader);
            handoff.Process(Filled(64, 1f), 1);
            Assert.That(handoff.HasEnded(reader), Is.True);
            return new WeakReference(reader);
        }
    }
}
