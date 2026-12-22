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
        private int _nextSession;
        private int _activeSession;
        private int _endedSession;
        private int _reading;
        private int _readSeq;
        private int _outputRate;

        internal int OutputRate
        {
            get => Volatile.Read(ref _outputRate);
            set => Volatile.Write(ref _outputRate, value);
        }

        internal int ActiveSession => Volatile.Read(ref _activeSession);

        internal void Attach(AudioRingHeader* ring)
        {
            Interlocked.Exchange(ref _ring, (IntPtr)ring);
        }

        internal int Attach(IAudioStream reader)
        {
            int session = ++_nextSession;
            if (session == 0)
            {
                session = ++_nextSession;
            }

            // 先归零会话号再切换流引用，最后发布新会话号，与音频线程的 s1 == s2 检查构成无锁撕裂防护
            Interlocked.Exchange(ref _activeSession, 0);
            Volatile.Write(ref _endedSession, 0);
            Interlocked.Exchange(ref _reader, reader);
            Volatile.Write(ref _activeSession, session);
            return session;
        }

        /// <summary>
        /// 主线程调用，不阻塞。返回 true 表示仍有一次读取在进行，<paramref name="seq"/> 供 <see cref="HasReadEnded"/> 使用。
        /// 同时清掉已结束的托管流，避免池化声源一直引用用户的流对象。
        /// </summary>
        internal bool Detach(out int seq)
        {
            Interlocked.Exchange(ref _ring, IntPtr.Zero);
            Interlocked.Exchange(ref _activeSession, 0);
            Interlocked.Exchange(ref _reader, null);
            Volatile.Write(ref _endedSession, 0);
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
            if (reader == null)
            {
                return false;
            }

            int active = Volatile.Read(ref _activeSession);
            return active != 0 && Volatile.Read(ref _endedSession) == active;
        }

        /// <summary>Filter 后端：把单声道流乘到全 1 载波上，音量、声像与 3D 衰减已由 Unity 作用于载波。断流时输出静音。</summary>
        internal void Process(float[] data, int channels)
        {
            Interlocked.Exchange(ref _reading, 1);
            try
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                IAudioStream reader = SnapshotReader(out int session);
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
                        RenderChunk(ring, reader, session, scratch, count, rate);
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

        /// <summary>Generator 后端的托管回调及确定性测试入口：输出单声道样本，断流时输出静音。</summary>
        internal void Render(float* destination, int frames)
        {
            Interlocked.Exchange(ref _reading, 1);
            try
            {
                var ring = (AudioRingHeader*)Volatile.Read(ref _ring);
                IAudioStream reader = SnapshotReader(out int session);
                int rate = Volatile.Read(ref _outputRate);
                for (int offset = 0; offset < frames; offset += ChunkFrames)
                {
                    int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                    if (ring == null && reader == null)
                    {
                        new Span<float>(destination + offset, count).Clear();
                        continue;
                    }

                    RenderChunk(ring, reader, session, destination + offset, count, rate);
                }
            }
            finally
            {
                Interlocked.Increment(ref _readSeq);
                Volatile.Write(ref _reading, 0);
            }
        }

        /// <summary>Generator 托管回调按整次 Process 执行一次 Dekker 握手，并校验会话号防止旧实例读取新流。</summary>
        internal void BeginManagedCallback(int expectedSession, out IAudioStream reader, out int rate)
        {
            Interlocked.Exchange(ref _reading, 1);
            if (expectedSession != 0 && Volatile.Read(ref _activeSession) == expectedSession)
            {
                IAudioStream candidate = Volatile.Read(ref _reader);
                reader = Volatile.Read(ref _activeSession) == expectedSession ? candidate : null;
            }
            else
            {
                reader = null;
            }

            rate = Volatile.Read(ref _outputRate);
        }

        private IAudioStream SnapshotReader(out int session)
        {
            int s1 = Volatile.Read(ref _activeSession);
            if (s1 == 0)
            {
                session = 0;
                return null;
            }

            IAudioStream candidate = Volatile.Read(ref _reader);
            int s2 = Volatile.Read(ref _activeSession);
            if (candidate == null || s1 != s2)
            {
                session = 0;
                return null;
            }

            session = s1;
            return candidate;
        }

        internal void ReadManagedChunk(IAudioStream reader, int session, float* destination, int count, int rate)
        {
            var samples = new Span<float>(destination, count);
            samples.Clear();
            if (reader == null || session == 0 || Volatile.Read(ref _endedSession) == session)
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
                MarkSessionEnded(session);
            }
        }

        internal void EndManagedCallback()
        {
            Interlocked.Increment(ref _readSeq);
            Volatile.Write(ref _reading, 0);
        }

        private void RenderChunk(AudioRingHeader* ring, IAudioStream reader, int session, float* destination, int count, int rate)
        {
            if (ring != null)
            {
                AudioRing.Render(ring, destination, count, rate);
                return;
            }

            ReadManagedChunk(reader, session, destination, count, rate);
        }

        private void MarkSessionEnded(int session)
        {
            while (Volatile.Read(ref _activeSession) == session)
            {
                int current = Volatile.Read(ref _endedSession);
                if (current == session || Interlocked.CompareExchange(ref _endedSession, session, current) == current)
                {
                    return;
                }
            }
        }
    }
}
