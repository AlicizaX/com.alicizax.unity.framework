using System;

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
        private AudioRingHeader* _ring;

        /// <param name="sampleRate">源采样率，与输出采样率不一致时线性插值。</param>
        /// <param name="capacityMs">容量，向上取整到 2 的幂帧数（48kHz 下 500ms 约 128KB）。</param>
        /// <param name="prebufferMs">开始播放或欠载后，积累到这个时长再出声。</param>
        /// <param name="maxLatencyMs">积压超过这个时长时丢弃最旧的数据，追回到预缓冲水位。</param>
        public AudioStreamBuffer(int sampleRate, int capacityMs = 500, int prebufferMs = 40, int maxLatencyMs = 200)
        {
            if (sampleRate < 1000 || sampleRate > 384000)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            }

            if (capacityMs <= 0 || prebufferMs < 0 || maxLatencyMs <= prebufferMs)
            {
                throw new ArgumentException("AudioStreamBuffer requires capacityMs > 0 and maxLatencyMs > prebufferMs >= 0.");
            }

            SampleRate = sampleRate;
            _ring = AudioRing.Create(sampleRate, MsToFrames(sampleRate, capacityMs), MsToFrames(sampleRate, prebufferMs), MsToFrames(sampleRate, maxLatencyMs));
            CapacityFrames = AudioRing.Capacity(_ring);
        }

        ~AudioStreamBuffer()
        {
            AudioRingHeader* ring = _ring;
            if (ring == null)
            {
                return;
            }

            _ring = null;
            AudioDiagnostics.ReportStreamLeak(SampleRate);
            AudioRing.Release(ring);
        }

        public int SampleRate { get; }

        public int CapacityFrames { get; }

        public bool IsDisposed => _ring == null;

        public bool IsCompleted => _ring != null && AudioRing.HasFlag(_ring, AudioRing.Completed);

        /// <summary>当前积压的帧数，按源采样率计。</summary>
        public int BufferedFrames => _ring != null ? AudioRing.BufferedFrames(_ring) : 0;

        public float BufferedMs => BufferedFrames * 1000f / SampleRate;

        /// <summary>统计：写满时丢弃的帧数。</summary>
        public int DroppedNewestFrames => _ring != null ? System.Threading.Volatile.Read(ref _ring->DroppedNewest) : 0;

        internal AudioRingHeader* Ring => _ring;

        /// <summary>写入单声道样本（-1..1），返回实际写入的数量；写满时丢弃多出的部分，Complete 后不再接受数据。</summary>
        public int Write(ReadOnlySpan<float> samples)
        {
            AudioRingHeader* ring = _ring;
            if (ring == null)
            {
                throw new ObjectDisposedException(nameof(AudioStreamBuffer));
            }

            fixed (float* source = samples)
            {
                return AudioRing.Write(ring, source, samples.Length);
            }
        }

        /// <summary>声明不再写入，正在播放的声源读完剩余数据后自然结束。</summary>
        public void Complete()
        {
            AudioRingHeader* ring = _ring;
            if (ring == null)
            {
                throw new ObjectDisposedException(nameof(AudioStreamBuffer));
            }

            AudioRing.Complete(ring);
        }

        public void Dispose()
        {
            AudioRingHeader* ring = _ring;
            if (ring == null)
            {
                return;
            }

            _ring = null;
            GC.SuppressFinalize(this);
            AudioRing.Release(ring);
        }

        private static int MsToFrames(int sampleRate, int milliseconds) => (int)((long)sampleRate * milliseconds / 1000);
    }
}
