using System;
using System.Threading;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 主线程与托管消费者之间的无等待交接，消费者为 Filter 后端的 OnAudioFilterRead 或 Generator 后端的托管回调。
    /// <para>
    /// Dekker 式握手：双方先用 <c>Interlocked</c> 写自己的标志，再读对方的标志，ARM 弱内存序下同样成立。
    /// <see cref="Detach"/> 返回 false 时，之后的读取都会看到已断开；返回 true 时仍有一次读取在进行，
    /// 原生内存要等 <see cref="HasReadEnded"/> 为 true 后再释放。
    /// </para>
    /// </summary>
    internal sealed unsafe class AudioStreamHandoff
    {
        /// <summary>固定大小的临时缓冲，分块处理，音频线程上不分配。</summary>
        internal const int ChunkFrames = 1024;

        private readonly float[] _scratch = new float[ChunkFrames];
        private IntPtr _ring;
        private IAudioStream _reader;
        private IAudioStream _endedReader;
        private int _reading;
        private int _readSeq;
        private int _outputRate;

        internal int OutputRate
        {
            get => Volatile.Read(ref _outputRate);
            set => Volatile.Write(ref _outputRate, value);
        }

        internal void Attach(AudioRingHeader* ring)
        {
            Interlocked.Exchange(ref _ring, (IntPtr)ring);
        }

        internal void Attach(IAudioStream reader)
        {
            Volatile.Write(ref _endedReader, null);
            Interlocked.Exchange(ref _reader, reader);
        }

        /// <summary>
        /// 主线程调用，不阻塞。返回 true 表示仍有一次读取在进行，<paramref name="seq"/> 供 <see cref="HasReadEnded"/> 使用。
        /// 同时清掉已结束的托管流，避免池化声源一直引用用户的流对象。
        /// </summary>
        internal bool Detach(out int seq)
        {
            Interlocked.Exchange(ref _ring, IntPtr.Zero);
            Interlocked.Exchange(ref _reader, null);
            Interlocked.Exchange(ref _endedReader, null);
            // 先取序号再读 _reading，否则会漏掉恰好在两次读取之间结束的那次读取
            seq = Volatile.Read(ref _readSeq);
            return Volatile.Read(ref _reading) != 0;
        }

        /// <summary>Detach 时正在进行的读取是否已结束。</summary>
        internal bool HasReadEnded(int seq)
        {
            return Volatile.Read(ref _reading) == 0 || Volatile.Read(ref _readSeq) != seq;
        }

        internal bool HasEnded(IAudioStream reader)
        {
            return reader != null && ReferenceEquals(Volatile.Read(ref _endedReader), reader);
        }

        /// <summary>Filter 后端：把单声道流乘到全 1 载波上，音量、声像与 3D 衰减已由 Unity 作用于载波。断流时输出静音。</summary>
        internal void Process(float[] data, int channels)
        {
            Interlocked.Exchange(ref _reading, 1);
            try
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                IAudioStream reader = Volatile.Read(ref _reader);
                if (ring == null && reader == null)
                {
                    Array.Clear(data, 0, data.Length);
                    return;
                }

                int frames = data.Length / channels;
                int rate = Volatile.Read(ref _outputRate);
                fixed (float* scratch = _scratch)
                {
                    for (int offset = 0; offset < frames; offset += ChunkFrames)
                    {
                        int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                        RenderChunk(ring, reader, scratch, count, rate);
                        for (int frame = 0, i = offset * channels; frame < count; frame++)
                        {
                            float sample = scratch[frame];
                            for (int c = 0; c < channels; c++, i++)
                            {
                                data[i] *= sample;
                            }
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Increment(ref _readSeq);
                Volatile.Write(ref _reading, 0);
            }
        }

        /// <summary>Generator 后端的托管回调：输出单声道样本，断流时输出静音。</summary>
        internal void Render(float* destination, int frames)
        {
            Interlocked.Exchange(ref _reading, 1);
            try
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                IAudioStream reader = Volatile.Read(ref _reader);
                int rate = Volatile.Read(ref _outputRate);
                for (int offset = 0; offset < frames; offset += ChunkFrames)
                {
                    int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                    if (ring == null && reader == null)
                    {
                        new Span<float>(destination + offset, count).Clear();
                        continue;
                    }

                    RenderChunk(ring, reader, destination + offset, count, rate);
                }
            }
            finally
            {
                Interlocked.Increment(ref _readSeq);
                Volatile.Write(ref _reading, 0);
            }
        }

        private void RenderChunk(AudioRingHeader* ring, IAudioStream reader, float* destination, int count, int rate)
        {
            if (ring != null)
            {
                AudioRing.Render(ring, destination, count, rate);
                return;
            }

            var samples = new Span<float>(destination, count);
            samples.Clear();
            if (ReferenceEquals(Volatile.Read(ref _endedReader), reader))
            {
                return;
            }

            bool alive;
            try
            {
                alive = reader.Read(samples, rate);
            }
            catch (Exception exception)
            {
                alive = false;
                Debug.LogException(exception);
            }

            if (!alive)
            {
                // 写入后再确认流仍挂着：若主线程已在此期间断开，撤回这次写入，否则流对象会一直被引用
                Interlocked.Exchange(ref _endedReader, reader);
                if (!ReferenceEquals(Volatile.Read(ref _reader), reader))
                {
                    Interlocked.CompareExchange(ref _endedReader, null, reader);
                }
            }
        }
    }
}
