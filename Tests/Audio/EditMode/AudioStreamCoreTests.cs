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

        [Test]
        public void WriteInt16ScalesLinearlyAcrossWrapAroundAndTracksOverflow()
        {
            using var buffer = new AudioStreamBuffer(48000, capacityMs: 1, prebufferMs: 0, maxLatencyMs: 1);
            // capacity = NextPowerOfTwo(64) = 64
            Assert.That(buffer.CapacityFrames, Is.EqualTo(64));
            var pcm = new short[] { short.MinValue, -16384, 0, 16384, short.MaxValue };
            Assert.That(buffer.WriteInt16(pcm), Is.EqualTo(5));

            var output = new float[5];
            Render(buffer.Ring, output, 48000);
            Assert.That(output[0], Is.EqualTo(-1f).Within(1e-6f));
            Assert.That(output[1], Is.EqualTo(-0.5f).Within(1e-6f));
            Assert.That(output[2], Is.EqualTo(0f));
            Assert.That(output[3], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(output[4], Is.EqualTo(32767f / 32768f).Within(1e-6f));

            // 跨越缓冲尾部回绕（write=5，写入 60 帧跨越 64 边界，且不超过 MaxLatencyFrames=63）
            using var wrapBuffer = new AudioStreamBuffer(48000, capacityMs: 1, prebufferMs: 0, maxLatencyMs: 2);
            Assert.That(wrapBuffer.CapacityFrames, Is.EqualTo(64));
            Assert.That(wrapBuffer.WriteInt16(pcm), Is.EqualTo(5));
            Render(wrapBuffer.Ring, output, 48000);

            var wrapInput = new short[60];
            for (int i = 0; i < wrapInput.Length; i++) wrapInput[i] = (short)((i + 1) * 100);
            Assert.That(wrapBuffer.WriteInt16(wrapInput), Is.EqualTo(60));

            var wrapped = new float[60];
            Render(wrapBuffer.Ring, wrapped, 48000);
            Assert.That(wrapped[0], Is.EqualTo(100f / 32768f).Within(1e-6f));
            Assert.That(wrapped[58], Is.EqualTo(5900f / 32768f).Within(1e-6f));
            Assert.That(wrapped[59], Is.EqualTo(6000f / 32768f).Within(1e-6f));

            // 写满溢出统计 DroppedNewestFrames，Complete 后拒绝写入
            var large = new short[80];
            Assert.That(wrapBuffer.WriteInt16(large), Is.EqualTo(64));
            Assert.That(wrapBuffer.DroppedNewestFrames, Is.EqualTo(16));

            wrapBuffer.Complete();
            Assert.That(wrapBuffer.WriteInt16(pcm), Is.Zero);
        }

        [Test]
        public void ConsumedFramesCountsOnlyRenderedSamplesAndIgnoresDropsAndResets()
        {
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            try
            {
                var output = new float[64];
                // 未达到预缓冲水位不增加 ConsumedFrames
                Write(ring, Sequence(100, 1));
                Render(ring, output, 48000);
                Assert.That(AudioRing.ConsumedFrames(ring), Is.Zero);

                // 超过 MaxLatencyFrames 丢弃旧帧不增加 ConsumedFrames，只计实际输出的 64 帧
                Write(ring, Sequence(900, 101));
                Render(ring, output, 48000);
                Assert.That(ring->DroppedOldest, Is.GreaterThan(0));
                Assert.That(AudioRing.ConsumedFrames(ring), Is.EqualTo(64));

                // Reset 跳过剩余缓冲不增加 ConsumedFrames
                AudioRing.Reset(ring);
                Render(ring, output, 48000);
                Assert.That(AudioRing.ConsumedFrames(ring), Is.EqualTo(64));

                // 重采样同样严格统计已渲染的输出帧数
                Write(ring, Filled(256, 0.25f));
                var resampled = new float[128];
                Render(ring, resampled, 24000);
                Assert.That(AudioRing.ConsumedFrames(ring), Is.EqualTo(64 + 128));
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test]
        public void FlushTailPlaysOutShortUtteranceThenRearmsWithoutCountingUnderrun()
        {
            using var buffer = new AudioStreamBuffer(48000, capacityMs: 100, prebufferMs: 10, maxLatencyMs: 50);
            // prebuffer = 480 帧；只写 100 帧不足预缓冲
            Assert.That(buffer.Write(Sequence(100, 1)), Is.EqualTo(100));
            var output = new float[64];
            Render(buffer.Ring, output, 48000);
            Assert.That(output, Has.All.Zero, "without FlushTail, below prebuffer stays muted");

            buffer.FlushTail();
            Assert.That(Render(buffer.Ring, output, 48000), Is.False);
            Assert.That(output[0], Is.EqualTo(1f));
            Assert.That(output[63], Is.EqualTo(64f));

            Assert.That(Render(buffer.Ring, output, 48000), Is.False);
            Assert.That(output[35], Is.EqualTo(100f));
            Assert.That(output[36], Is.Zero);
            Assert.That(buffer.Ring->Underruns, Is.Zero, "intentional FlushTail drain is not an underrun");
            Assert.That(buffer.Ring->Primed, Is.Zero, "rearms prebuffer for the next utterance");
            Assert.That(buffer.IsCompleted, Is.False);

            // 恰好等于回调帧数（64 帧）的尾包也能无假欠载重新进入预缓冲
            Assert.That(buffer.Write(Sequence(64, 201)), Is.EqualTo(64));
            buffer.FlushTail();
            Render(buffer.Ring, output, 48000);
            Assert.That(output[0], Is.EqualTo(201f));
            Assert.That(output[63], Is.EqualTo(264f));
            Assert.That(buffer.Ring->Primed, Is.Zero);
            Render(buffer.Ring, output, 48000);
            Assert.That(output, Has.All.Zero);
            Assert.That(buffer.Ring->Underruns, Is.Zero);
        }

        [Test]
        public void ResetHandlesFullDetachedBufferAttachedResetAndStalePreResetFlushTail()
        {
            // 1. 已解绑满缓冲快路径：立即释放全部空间，不丢新数据
            using (var detached = new AudioStreamBuffer(48000, capacityMs: 1, prebufferMs: 0, maxLatencyMs: 1))
            {
                Assert.That(detached.Write(Filled(detached.CapacityFrames, 1f)), Is.EqualTo(detached.CapacityFrames));
                Assert.That(detached.BufferedFrames, Is.EqualTo(detached.CapacityFrames));
                detached.Reset();
                Assert.That(detached.BufferedFrames, Is.Zero);
                Assert.That(detached.Write(Filled(detached.CapacityFrames, 0.5f)), Is.EqualTo(detached.CapacityFrames));
                Assert.That(detached.DroppedNewestFrames, Is.Zero);
            }

            // 2. 已绑定消费者路径：Reset 撤销先前未消费的 FlushTail，且保留 Reset 之后写入的新数据
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            try
            {
                Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
                Write(ring, Sequence(60, 1));
                AudioRing.FlushTail(ring);
                AudioRing.Reset(ring);

                // Reset 之后写入 40 帧新数据（不足 128 预缓冲），旧 FlushTail 必须失效
                Write(ring, Sequence(40, 500));
                var output = new float[64];
                Render(ring, output, 48000);
                Assert.That(output, Has.All.Zero, "stale pre-Reset FlushTail must not bypass prebuffer for post-Reset audio");
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(40));

                // 再次调用 FlushTail 放行新写入的 40 帧
                AudioRing.FlushTail(ring);
                Render(ring, output, 48000);
                Assert.That(output[0], Is.EqualTo(500f));
                Assert.That(output[39], Is.EqualTo(539f));

                // 3. 绑定期间收到 Reset 后直接 ReleaseConsumer，消费权归还时立即同步清空积压
                Write(ring, Sequence(100, 900));
                AudioRing.Reset(ring);
                AudioRing.ReleaseConsumer(ring);
                Assert.That(AudioRing.BufferedFrames(ring), Is.Zero);
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test]
        public void SmoothUnderrunDecaysExponentiallyAndResetsOnConsumerRelease()
        {
            using var smooth = new AudioStreamBuffer(48000, capacityMs: 100, prebufferMs: 0, maxLatencyMs: 50, smoothUnderrun: true);
            Assert.That(AudioRing.TryAcquireConsumer(smooth.Ring), Is.True);
            smooth.Write(Filled(4, 0.8f));

            // 前 4 帧为真实样本，随后 16 帧按 0.85 指数衰减（尚未衰减至阈值，跨回调继续衰减）
            var first = new float[20];
            Render(smooth.Ring, first, 48000);
            Assert.That(first[3], Is.EqualTo(0.8f));
            Assert.That(first[4], Is.EqualTo(0.8f * 0.85f).Within(1e-5f));
            Assert.That(first[5], Is.EqualTo(0.8f * 0.85f * 0.85f).Within(1e-5f));
            Assert.That(first[19], Is.GreaterThan(0f));
            Assert.That(first[19], Is.LessThan(first[4]));

            var second = new float[64];
            Render(smooth.Ring, second, 48000);
            Assert.That(second[0], Is.EqualTo(first[19] * 0.85f).Within(1e-5f));
            Assert.That(second[63], Is.Zero, "decays smoothly to exact zero within ~56 samples");

            // ReleaseConsumer 清零 LastSample，下一路消费者不会残留旧衰减尾
            smooth.Write(Filled(4, 0.9f));
            var tailCheck = new float[4];
            Render(smooth.Ring, tailCheck, 48000);
            Assert.That(smooth.Ring->LastSample, Is.EqualTo(0.9f));
            AudioRing.ReleaseConsumer(smooth.Ring);
            Assert.That(smooth.Ring->LastSample, Is.Zero);
        }

        [Test, Timeout(30000)]
        public void ConcurrentWriteFlushAndResetMaintainLockFreeInvariants()
        {
            var ring = AudioRing.Create(48000, 4096, 128, 2048, smoothUnderrun: true);
            Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
            IntPtr handle = (IntPtr)ring;
            int done = 0;
            Exception failure = null;

            var producer = new Thread(() =>
            {
                try
                {
                    var r = (AudioRingHeader*)handle;
                    var chunk = new float[96];
                    for (int i = 0; i < chunk.Length; i++) chunk[i] = 0.25f;
                    fixed (float* src = chunk)
                    {
                        for (int iter = 0; iter < 20_000; iter++)
                        {
                            AudioRing.Write(r, src, chunk.Length);
                            if ((iter & 31) == 0) AudioRing.FlushTail(r);
                            if ((iter & 127) == 0) AudioRing.Reset(r);
                            if ((iter & 7) == 0) Thread.Yield();
                        }
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Volatile.Write(ref done, 1);
                }
            }) { IsBackground = true };

            int lastConsumed = 0;
            int renderedCallbacks = 0;
            producer.Start();
            try
            {
                var output = new float[128];
                fixed (float* dst = output)
                {
                    while (Volatile.Read(ref done) == 0)
                    {
                        AudioRing.Render(ring, dst, output.Length, 48000);
                        renderedCallbacks++;
                        int buffered = AudioRing.BufferedFrames(ring);
                        Assert.That(buffered, Is.GreaterThanOrEqualTo(0));
                        Assert.That(buffered, Is.LessThanOrEqualTo(AudioRing.Capacity(ring)));
                        int consumed = AudioRing.ConsumedFrames(ring);
                        Assert.That(consumed - lastConsumed, Is.GreaterThanOrEqualTo(0));
                        lastConsumed = consumed;
                    }
                }
            }
            finally
            {
                producer.Join(5000);
                AudioRing.ReleaseConsumerAndRef(ring);
            }

            Assert.That(failure, Is.Null);
            Assert.That(renderedCallbacks, Is.GreaterThan(0));
        }

        [Test]
        public void IndexWrapAroundAcrossIntMaxValuePreservesWriteRenderFlushResetAndMetrics()
        {
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            try
            {
                // 把索引定位在 int.MaxValue - 32，覆盖 32 位有符号整数正负回绕
                int start = int.MaxValue - 32;
                ring->Write = start;
                ring->Read = start;
                ring->ConsumedFrames = int.MaxValue - 16;

                Assert.That(Write(ring, Sequence(160, 1)), Is.EqualTo(160));
                Assert.That(ring->Write, Is.LessThan(0), "Write naturally wrapped past int.MaxValue");
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(160));

                var output = new float[64];
                Render(ring, output, 48000);
                Assert.That(output[0], Is.EqualTo(1f));
                Assert.That(output[63], Is.EqualTo(64f));
                Assert.That(ring->Read, Is.LessThan(0), "Read naturally wrapped past int.MaxValue");
                Assert.That(AudioRing.BufferedFrames(ring), Is.EqualTo(96));
                Assert.That(unchecked(AudioRing.ConsumedFrames(ring) - (int.MaxValue - 16)), Is.EqualTo(64));

                // 跨越边界后继续验证 WriteInt16、FlushTail、Reset 与 ReleaseConsumer
                Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
                AudioRing.Reset(ring);
                Render(ring, output, 48000);
                Assert.That(AudioRing.BufferedFrames(ring), Is.Zero);

                var pcm = new short[40];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)((i + 1) * 256);
                fixed (short* p = pcm) Assert.That(AudioRing.WriteInt16(ring, p, pcm.Length), Is.EqualTo(40));
                AudioRing.FlushTail(ring);
                Render(ring, output, 48000);
                Assert.That(output[0], Is.EqualTo(256f / 32768f).Within(1e-6f));
                Assert.That(output[39], Is.EqualTo(40 * 256f / 32768f).Within(1e-6f));
                Assert.That(ring->Underruns, Is.Zero);

                AudioRing.ReleaseConsumer(ring);
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [TestCase(8000, 48000, 3)]
        [TestCase(8000, 48000, 19)]
        [TestCase(8000, 48000, 20)]
        [TestCase(16000, 48000, 32)]
        [TestCase(48000, 24000, 64)]
        public void FlushTailWithLinearResamplerPlaysFractionalTailWithoutFalseUnderrun(int sourceRate, int outputRate, int inputFrames)
        {
            var ring = AudioRing.Create(sourceRate, 1024, 256, 512, smoothUnderrun: true);
            try
            {
                Write(ring, Filled(inputFrames, 0.5f));
                AudioRing.FlushTail(ring);

                // 按 16 帧小片分块渲染，强迫在 read==write 且 Phase<1.0 的回调边界切分
                int totalNonZero = 0;
                var slice = new float[16];
                for (int step = 0; step < 32; step++)
                {
                    Render(ring, slice, outputRate);
                    for (int i = 0; i < slice.Length; i++)
                    {
                        if (Math.Abs(slice[i]) > 1e-4f) totalNonZero++;
                    }
                }

                int expectedMinOutput = (int)((long)inputFrames * outputRate / sourceRate);
                Assert.That(totalNonZero, Is.GreaterThanOrEqualTo(expectedMinOutput), "all resampled tail frames must render before disarming");
                Assert.That(ring->Underruns, Is.Zero, "FlushTail with resampler must never trigger false underrun");
                Assert.That(ring->Primed, Is.Zero, "rearms prebuffer once fractional tail finishes");
                Assert.That(AudioRing.BufferedFrames(ring), Is.Zero);
            }
            finally
            {
                AudioRing.Release(ring);
            }
        }

        [Test, Timeout(30000)]
        public void ReleaseConsumerPreservesPostResetFlushTailAndClosesDekkerRaceWithReset()
        {
            // 1. 保留未消费的有效 FlushTail
            var ring = AudioRing.Create(48000, 1024, 128, 512);
            try
            {
                Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
                Write(ring, Sequence(40, 10));
                AudioRing.FlushTail(ring);
                AudioRing.ReleaseConsumer(ring);

                Assert.That(AudioRing.TryAcquireConsumer(ring), Is.True);
                var output = new float[64];
                Render(ring, output, 48000);
                Assert.That(output[0], Is.EqualTo(10f));
                Assert.That(output[39], Is.EqualTo(49f));
                Assert.That(ring->Underruns, Is.Zero);
                AudioRing.ReleaseConsumer(ring);
            }
            finally
            {
                AudioRing.Release(ring);
            }

            // 2. 并发 Dekker 压力：Reset() 与 TryAcquireConsumer/ReleaseConsumer 竞争绝不丢唤醒、绝不误报 StreamAlreadyPlaying
            var stress = AudioRing.Create(48000, 64, 0, 63);
            IntPtr handle = (IntPtr)stress;
            int stop = 0;
            int falseAcquireFailures = 0;
            int stuckFullResets = 0;
            Exception failure = null;

            var consumerOwner = new Thread(() =>
            {
                try
                {
                    var r = (AudioRingHeader*)handle;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        if (!AudioRing.TryAcquireConsumer(r))
                        {
                            Interlocked.Increment(ref falseAcquireFailures);
                            continue;
                        }

                        Thread.SpinWait(8);
                        AudioRing.ReleaseConsumer(r);
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }) { IsBackground = true };

            consumerOwner.Start();
            try
            {
                var full = Filled(64, 1f);
                fixed (float* src = full)
                {
                    for (int i = 0; i < 20_000; i++)
                    {
                        AudioRing.Write(stress, src, full.Length);
                        AudioRing.Reset(stress);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                consumerOwner.Join(5000);
            }

            // 停止消费者后再做一次终态 Reset 验证
            AudioRing.Reset(stress);
            if (AudioRing.BufferedFrames(stress) != 0) stuckFullResets++;
            AudioRing.Release(stress);

            Assert.That(failure, Is.Null);
            Assert.That(falseAcquireFailures, Is.Zero, "Resetting flag must never cause TryAcquireConsumer to fail spuriously");
            Assert.That(stuckFullResets, Is.Zero);
        }

        [Test, Timeout(30000)]
        public void ConcurrentWriteAndFlushTailProduceZeroFalseUnderrunsAndObserverSeesBoundedBufferedFrames()
        {
            var ring = AudioRing.Create(48000, 4096, 256, 2048);
            IntPtr handle = (IntPtr)ring;
            int done = 0;
            int outOfBounds = 0;
            Exception failure = null;

            // 第三观察者线程并发读取 BufferedFrames，验证绝不出现负值或超过容量
            var observer = new Thread(() =>
            {
                var r = (AudioRingHeader*)handle;
                int cap = AudioRing.Capacity(r);
                while (Volatile.Read(ref done) == 0)
                {
                    int b = AudioRing.BufferedFrames(r);
                    if (b < 0 || b > cap) Interlocked.Increment(ref outOfBounds);
                }
            }) { IsBackground = true };

            var producer = new Thread(() =>
            {
                try
                {
                    var r = (AudioRingHeader*)handle;
                    var burst = Filled(96, 1f);
                    fixed (float* src = burst)
                    {
                        for (int u = 0; u < 2000; u++)
                        {
                            // 等待上一段彻底播空再写下一段短句（96 < 256 prebuffer），严格验证 FlushTail 与 Write 顺序
                            while (AudioRing.BufferedFrames(r) > 0) Thread.Yield();
                            AudioRing.Write(r, src, burst.Length);
                            AudioRing.FlushTail(r);
                        }
                    }

                    while (AudioRing.BufferedFrames(r) > 0) Thread.Yield();
                    AudioRing.Complete(r);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Volatile.Write(ref done, 1);
                }
            }) { IsBackground = true };

            observer.Start();
            producer.Start();
            try
            {
                var output = new float[128];
                fixed (float* dst = output)
                {
                    while (!AudioRing.Render(ring, dst, output.Length, 48000))
                    {
                        Thread.Yield();
                    }
                }
            }
            finally
            {
                producer.Join(10000);
                Volatile.Write(ref done, 1);
                observer.Join(5000);
            }

            int underruns = ring->Underruns;
            AudioRing.Release(ring);

            Assert.That(failure, Is.Null);
            Assert.That(outOfBounds, Is.Zero);
            Assert.That(underruns, Is.Zero, "FlushTail ordered before Write read must never produce mid-utterance false underruns");
        }

        [Test]
        public void AudioStreamBufferRejectsOverflowCapacityAndGuardsDisposedOperations()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new AudioStreamBuffer(384000, capacityMs: 3_000_000));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AudioStreamBuffer(48000, capacityMs: 10_000_000));

            var buffer = new AudioStreamBuffer(48000, prebufferMs: 0);
            // 多线程并发 Dispose 不得触发双释放
            var gate = new ManualResetEventSlim(false);
            var threads = new Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    gate.Wait();
                    buffer.Dispose();
                });
                threads[i].Start();
            }

            gate.Set();
            foreach (var t in threads) t.Join(5000);

            Assert.That(buffer.IsDisposed, Is.True);
            Assert.Throws<ObjectDisposedException>(() => buffer.WriteInt16(new short[4]));
            Assert.Throws<ObjectDisposedException>(() => buffer.FlushTail());
            Assert.Throws<ObjectDisposedException>(() => buffer.Reset());
        }

        [Test]
        public void HandoffSessionPreventsEndedReaderAbaAcrossSameReaderReplay()
        {
            var handoff = new AudioStreamHandoff { OutputRate = 48000 };
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var reader = new BlockingEndReader(entered, release);

            handoff.Attach(reader);
            var audio = new Thread(() => handoff.Process(Filled(32, 1f), 1)) { IsBackground = true };
            audio.Start();
            Assert.That(entered.Wait(2000), Is.True);

            // 旧回调仍在执行 Read() 时，主线程 Detach 并立即重播同一个 reader 实例
            Assert.That(handoff.Detach(out _), Is.True);
            reader.StayAlive = true;
            handoff.Attach(reader);

            // 放行旧会话的 Read() 返回 false，不得污染新会话的 HasEnded
            release.Set();
            Assert.That(audio.Join(2000), Is.True);
            Assert.That(handoff.HasEnded(reader), Is.False, "stale session ending must not poison replayed reader");
            handoff.Detach(out _);
        }

        private sealed class BlockingEndReader : IAudioStream
        {
            private readonly ManualResetEventSlim _entered;
            private readonly ManualResetEventSlim _release;
            public volatile bool StayAlive;

            public BlockingEndReader(ManualResetEventSlim entered, ManualResetEventSlim release)
            {
                _entered = entered;
                _release = release;
            }

            public bool Read(Span<float> samples, int sampleRate)
            {
                samples.Clear();
                if (!StayAlive)
                {
                    _entered.Set();
                    _release.Wait(2000);
                    return false;
                }

                return true;
            }
        }

        [Test, Timeout(30000)]
        public void DoubleResetBurstRacingReleaseConsumerNeverLeavesDetachedRingFull()
        {
            var ring = AudioRing.Create(48000, 64, 0, 63);
            IntPtr handle = (IntPtr)ring;
            int stop = 0;
            Exception failure = null;

            // 主线程侧持续 Acquire -> ReleaseConsumer；生产者侧高频执行 Write(64) -> Reset #1 -> Write(64) -> Reset #2
            var consumerOwner = new Thread(() =>
            {
                try
                {
                    var r = (AudioRingHeader*)handle;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        if (AudioRing.TryAcquireConsumer(r))
                        {
                            AudioRing.ReleaseConsumer(r);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }) { IsBackground = true };

            consumerOwner.Start();
            try
            {
                var full = Filled(64, 0.5f);
                fixed (float* src = full)
                {
                    for (int i = 0; i < 25_000; i++)
                    {
                        AudioRing.Write(ring, src, full.Length);
                        AudioRing.Reset(ring);
                        AudioRing.Write(ring, src, full.Length);
                        AudioRing.Reset(ring);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                consumerOwner.Join(5000);
            }

            // 消费者线程已退出，最后一次 Reset 之后必然完全清空（绝不会因 Resetting 竞争遗留满缓冲）
            Assert.That(failure, Is.Null);
            Assert.That(AudioRing.BufferedFrames(ring), Is.Zero, "double Reset burst racing ReleaseConsumer must never leave detached ring full");
            AudioRing.Release(ring);
        }

#if !UNITY_WEBGL && ALICIZAX_AUDIO_GENERATOR && !ALICIZAX_AUDIO_FORCE_FILTER
        [Test, Timeout(60000)]
        public void AudioStreamSlotDekkerNeverObservesFreedOrStaleRingAfterDetachAndDrainTimeoutReleasesToken()
        {
            var ring = AudioRing.Create(48000, 256, 0, 128);
            var slot = AudioStreamSlot.Create(48000);
            IntPtr slotHandle = (IntPtr)slot;
            int allowed = 0;
            int reads = 0;
            int violations = 0;
            int stop = 0;

            var audio = new Thread(() =>
            {
                var s = (AudioStreamSlot*)slotHandle;
                while (Volatile.Read(ref stop) == 0)
                {
                    AudioRingHeader* r = AudioStreamSlot.BeginRead(s);
                    if (r != null)
                    {
                        Interlocked.Increment(ref reads);
                        if (Volatile.Read(ref allowed) == 0) Interlocked.Increment(ref violations);
                    }

                    AudioStreamSlot.EndRead(s);
                }
            }) { IsBackground = true };

            audio.Start();
            try
            {
                for (int i = 0; i < 100_000; i++)
                {
                    Volatile.Write(ref allowed, 1);
                    AudioStreamSlot.Attach(slot, ring);
                    if ((i & 7) == 0) Thread.SpinWait(32);
                    if (AudioStreamSlot.Detach(slot, out int seq))
                    {
                        var spin = new SpinWait();
                        while (!AudioStreamSlot.HasReadEnded(slot, seq)) spin.SpinOnce();
                    }

                    Volatile.Write(ref allowed, 0);
                }
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                audio.Join(5000);
                AudioStreamSlot.Release(slot);
                AudioRing.Release(ring);
            }

            Assert.That(reads, Is.GreaterThan(0));
            Assert.That(violations, Is.Zero);

            // 验证 Drain 超时后仍释放交接槽令牌引用，待实例 Dispose 时 RefCount 准确归零释放
            var stuckSlot = AudioStreamSlot.Create(48000);
            var abandonedRing = AudioRing.Create(48000, 64, 0, 32);
            AudioStreamSlot.Retain(stuckSlot); // 模拟存活中的 GeneratorInstance
            AudioStreamSlot.BeginRead(stuckSlot); // 卡住 Reading == 1
            var queue = new AudioStreamReleaseQueue(4);
            var go = new GameObject("drain-timeout-port");
            try
            {
                var source = go.AddComponent<AudioSource>();
                var port = AudioStreamPort.Create(source, null, new AudioPlatform());
                queue.Add(port, (IntPtr)stuckSlot, abandonedRing, stuckSlot->ReadSeq);
                queue.Drain(1);
                Assert.That(queue.Count, Is.Zero);
                Assert.That(stuckSlot->RefCount, Is.EqualTo(1), "Drain timeout must release queue's slot token ref");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                AudioStreamSlot.EndRead(stuckSlot);
                AudioStreamSlot.Release(stuckSlot);
                AudioRing.Release(abandonedRing);
            }
        }
#endif
    }
}
