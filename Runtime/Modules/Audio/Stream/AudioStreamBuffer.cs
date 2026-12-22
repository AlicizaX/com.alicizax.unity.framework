using System;
using System.Threading;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 单声道 PCM 流的原生环形缓冲，用于网络语音、程序合成音等。生产者固定在<b>一个</b>线程上 <see cref="Write"/>，
    /// 通过 <see cref="AudioPlayDesc.Stream(AudioType, AudioStreamBuffer)"/> 播放，消费端不加锁、不分配。
    /// <para>
    /// 内存由引用计数管理：本对象与正在播放的声源各持有一个引用，最后一个释放时回收。
    /// 应在生产者停止写入后 <see cref="Dispose"/>；未释放时由终结器回收，诊断构建会给出泄漏警告。
    /// 不支持流的平台上同样可以构造、写入和释放，只是没有消费者。
    /// </para>
    /// </summary>
    public sealed unsafe class AudioStreamBuffer : IDisposable
    {
        /// <summary>单缓冲最大帧数上限（2^24 ≈ 64 MB 浮点 PCM），避免整数溢出导致非法原生分配。</summary>
        internal const int MaxCapacityFrames = 1 << 24;

        private IntPtr _ring;

        /// <param name="sampleRate">源采样率，与输出采样率不一致时线性插值。</param>
        /// <param name="capacityMs">容量，向上取整到 2 的幂帧数（48kHz 下 500ms 约 128KB）。</param>
        /// <param name="prebufferMs">开始播放或欠载后，积累到这个时长再出声。</param>
        /// <param name="maxLatencyMs">积压超过这个时长时丢弃最旧的数据，追回到预缓冲水位。</param>
        /// <param name="smoothUnderrun">为 true 时欠载与尾包结束按指数衰减平滑归零（适合实时语音防爆音）；默认 false 直接补零。</param>
        public AudioStreamBuffer(int sampleRate, int capacityMs = 500, int prebufferMs = 40, int maxLatencyMs = 200, bool smoothUnderrun = false)
        {
            if (sampleRate < 1000 || sampleRate > 384000)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            }

            if (capacityMs <= 0 || prebufferMs < 0 || maxLatencyMs <= prebufferMs)
            {
                throw new ArgumentException("AudioStreamBuffer requires capacityMs > 0 and maxLatencyMs > prebufferMs >= 0.");
            }

            long capacityFrames = (long)sampleRate * capacityMs / 1000L;
            if (capacityFrames > MaxCapacityFrames)
            {
                throw new ArgumentOutOfRangeException(nameof(capacityMs), "AudioStreamBuffer capacity exceeds the maximum supported frame count.");
            }

            int prebufferFrames = ClampLongToInt((long)sampleRate * prebufferMs / 1000L, MaxCapacityFrames);
            int maxLatencyFrames = ClampLongToInt((long)sampleRate * maxLatencyMs / 1000L, MaxCapacityFrames);

            SampleRate = sampleRate;
            AudioRingHeader* ring = AudioRing.Create(sampleRate, (int)capacityFrames, prebufferFrames, maxLatencyFrames, smoothUnderrun);
            _ring = (IntPtr)ring;
            CapacityFrames = AudioRing.Capacity(ring);
        }

        ~AudioStreamBuffer()
        {
            var ring = (AudioRingHeader*)Interlocked.Exchange(ref _ring, IntPtr.Zero);
            if (ring == null)
            {
                return;
            }

            AudioDiagnostics.ReportStreamLeak(SampleRate);
            AudioRing.Release(ring);
        }

        public int SampleRate { get; }

        public int CapacityFrames { get; }

        public bool IsDisposed => Volatile.Read(ref _ring) == IntPtr.Zero;

        public bool IsCompleted
        {
            get
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                bool completed = ring != null && AudioRing.HasFlag(ring, AudioRing.Completed);
                GC.KeepAlive(this);
                return completed;
            }
        }

        /// <summary>当前积压的帧数，按源采样率计。</summary>
        public int BufferedFrames
        {
            get
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                int frames = ring != null ? AudioRing.BufferedFrames(ring) : 0;
                GC.KeepAlive(this);
                return frames;
            }
        }

        public float BufferedMs => BufferedFrames * 1000f / SampleRate;

        /// <summary>统计：写满时丢弃的帧数。</summary>
        public int DroppedNewestFrames
        {
            get
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                int dropped = ring != null ? Volatile.Read(ref ring->DroppedNewest) : 0;
                GC.KeepAlive(this);
                return dropped;
            }
        }

        /// <summary>消费者已实际渲染输出的样本帧数（自然回绕，不含延迟丢弃或 Reset 跳过），可用于判断流是否仍在持续播放。</summary>
        public int ConsumedFrames
        {
            get
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                int consumed = ring != null ? AudioRing.ConsumedFrames(ring) : 0;
                GC.KeepAlive(this);
                return consumed;
            }
        }

        internal AudioRingHeader* Ring => (AudioRingHeader*)Volatile.Read(ref _ring);

        /// <summary>写入单声道样本（-1..1），返回实际写入的数量；写满时丢弃多出的部分，Complete 后不再接受数据。</summary>
        public int Write(ReadOnlySpan<float> samples)
        {
            AudioRingHeader* ring = RequireRing();
            int written;
            fixed (float* source = samples)
            {
                written = AudioRing.Write(ring, source, samples.Length);
            }

            GC.KeepAlive(this);
            return written;
        }

        /// <summary>写入 16-bit 线性单声道 PCM（严格线性无损缩放 × 1/32768），返回实际写入的数量。</summary>
        public int WriteInt16(ReadOnlySpan<short> pcm)
        {
            AudioRingHeader* ring = RequireRing();
            int written;
            fixed (short* source = pcm)
            {
                written = AudioRing.WriteInt16(ring, source, pcm.Length);
            }

            GC.KeepAlive(this);
            return written;
        }

        /// <summary>放行当前已写入但不足预缓冲水位的尾包，允许消费者立即播完该段后重新进入预缓冲（不结束流）。</summary>
        public void FlushTail()
        {
            AudioRingHeader* ring = RequireRing();
            AudioRing.FlushTail(ring);
            GC.KeepAlive(this);
        }

        /// <summary>清空尚未播放的积压样本并重置预缓冲状态，同时撤销未生效的 <see cref="FlushTail"/>。</summary>
        public void Reset()
        {
            AudioRingHeader* ring = RequireRing();
            AudioRing.Reset(ring);
            GC.KeepAlive(this);
        }

        /// <summary>声明不再写入，正在播放的声源读完剩余数据后自然结束。</summary>
        public void Complete()
        {
            AudioRingHeader* ring = RequireRing();
            AudioRing.Complete(ring);
            GC.KeepAlive(this);
        }

        public void Dispose()
        {
            var ring = (AudioRingHeader*)Interlocked.Exchange(ref _ring, IntPtr.Zero);
            if (ring == null)
            {
                return;
            }

            GC.SuppressFinalize(this);
            AudioRing.Release(ring);
        }

        private AudioRingHeader* RequireRing()
        {
            var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
            if (ring == null)
            {
                throw new ObjectDisposedException(nameof(AudioStreamBuffer));
            }

            return ring;
        }

        private static int ClampLongToInt(long value, int max) => value <= 0L ? 0 : value >= max ? max : (int)value;
    }
}
