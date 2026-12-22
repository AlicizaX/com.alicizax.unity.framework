#if (ALICIZAX_BURST || ALICIZAX_BURST_BUILTIN) && !ALICIZAX_AUDIO_DISABLE_BURST
#define ALICIZAX_AUDIO_REALTIME_BURST
#endif
#if !UNITY_WEBGL && ALICIZAX_AUDIO_GENERATOR && !ALICIZAX_AUDIO_FORCE_FILTER
using System;
using System.Runtime.InteropServices;
using System.Threading;
#if ALICIZAX_AUDIO_REALTIME_BURST
using Unity.Burst;
#endif
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.IntegerTime;
using UnityEngine;
using UnityEngine.Audio;
using static UnityEngine.Audio.ProcessorInstance;
// CreateInstance 的参数类型：6.3 ~ 6.6 为 ProcessorInstance.CreationParameters，6.7 起为 GeneratorInstance.CreationParameters
#if ALICIZAX_AUDIO_GENERATOR_6000_7
using GeneratorCreationParameters = UnityEngine.Audio.GeneratorInstance.CreationParameters;
#else
using GeneratorCreationParameters = UnityEngine.Audio.ProcessorInstance.CreationParameters;
#endif

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// Generator 后端（6.3+）：<c>source.generator = port</c>，播放时由 Unity 调用 <see cref="CreateInstance"/>。
    /// <list type="bullet">
    /// <item>环形缓冲走 <see cref="RingRealtime"/>：只访问原生内存；启用 Burst 时 <c>isRealtime == true</c>，禁用 Burst 退回托管执行时按 SAP 约定 <c>isRealtime == false</c>。</item>
    /// <item>托管 <see cref="IAudioStream"/> 走独立的 <see cref="AudioStreamCallbackGenerator"/>（<c>isRealtime == false</c>）。</item>
    /// </list>
    /// 每次环形缓冲播放会话独占一个单向 <see cref="AudioStreamSlot"/>，绝不在旧实例尚未销毁时复用同一槽位，
    /// 从根源消除快速抢占/重播时新旧 <see cref="GeneratorInstance"/> 并发读写同一环形缓冲或误清 Reading 标志的风险。
    /// </summary>
    internal sealed unsafe partial class AudioStreamPort : IAudioGenerator
    {
        internal const AudioStreamBackend Backend = AudioStreamBackend.Generator;
#if ALICIZAX_AUDIO_REALTIME_BURST
        internal const bool RealtimeBurst = true;
#else
        internal const bool RealtimeBurst = false;
#endif

        private readonly AudioStreamHandoff _handoff = new AudioStreamHandoff();
        private AudioPlatform _platform;
        private AudioStreamCallbackGenerator _callbackGenerator;
        private AudioStreamSlot* _activeSlot;

        public bool isFinite => false;
        public bool isRealtime => RealtimeBurst;
        public DiscreteTime? length => null;

        internal static AudioStreamPort Create(AudioSource source, AudioClip carrier, AudioPlatform platform)
        {
            AudioStreamPort port = source.gameObject.AddComponent<AudioStreamPort>();
            port._source = source;
            port._platform = platform;
            port._handoff.OutputRate = platform.OutputSampleRate;
            source.generator = port;
            return port;
        }

        public GeneratorInstance CreateInstance(ControlContext context, AudioFormat? nestedConfiguration, GeneratorCreationParameters creationParameters)
        {
            AudioStreamSlot* slot = _activeSlot;
            if (slot != null)
            {
                AudioStreamSlot.Retain(slot);
            }

            try
            {
                return context.AllocateGenerator(new RingRealtime { Slot = slot }, new RingControl { Slot = slot },
                    nestedConfiguration, creationParameters);
            }
            catch
            {
                if (slot != null)
                {
                    AudioStreamSlot.Release(slot);
                }

                throw;
            }
        }

        /// <summary>只有环形缓冲需要延迟释放；令牌即本次会话独占的 <see cref="AudioStreamSlot"/>。</summary>
        internal bool HasReadEnded(IntPtr token, int seq)
        {
            return token == IntPtr.Zero || AudioStreamSlot.HasReadEnded((AudioStreamSlot*)token, seq);
        }

        internal static void ReleaseDetachToken(IntPtr token)
        {
            if (token != IntPtr.Zero)
            {
                AudioStreamSlot.Release((AudioStreamSlot*)token);
            }
        }

        internal void OnAudioReset(int outputSampleRate, AudioClip carrier)
        {
            _handoff.OutputRate = outputSampleRate;
            if (_activeSlot != null)
            {
                Volatile.Write(ref _activeSlot->OutputRate, outputSampleRate);
            }
        }

        internal void RebindCarrier(AudioClip carrier)
        {
        }

        private void AttachBackend(AudioRingHeader* ring)
        {
            if (_activeSlot != null)
            {
                AudioStreamSlot.Release(_activeSlot);
                _activeSlot = null;
            }

            // 每次播放会话分配独立的单向交接槽，旧 GeneratorInstance 只能看到其旧槽位的 Ring==null，绝不干扰新流
            AudioStreamSlot* slot = AudioStreamSlot.Create(_platform.OutputSampleRate);
            AudioStreamSlot.Attach(slot, ring);
            _activeSlot = slot;
            if (_source != null && !ReferenceEquals(_source.generator, this))
            {
                _source.generator = this;
            }
        }

        private void AttachBackend(IAudioStream reader)
        {
            _handoff.OutputRate = _platform.OutputSampleRate;
            _handoff.Attach(reader);
            if (_callbackGenerator == null)
            {
                _callbackGenerator = AudioStreamCallbackGenerator.Create(_handoff);
            }

            if (_source != null && !ReferenceEquals(_source.generator, _callbackGenerator))
            {
                _source.generator = _callbackGenerator;
            }
        }

        private bool DetachBackend(out IntPtr releaseToken, out int seq)
        {
            // 托管流没有原生内存，正在进行的 Read 自然结束即可
            _handoff.Detach(out _);
            AudioStreamSlot* slot = _activeSlot;
            _activeSlot = null;
            if (slot == null)
            {
                releaseToken = IntPtr.Zero;
                seq = 0;
                return false;
            }

            releaseToken = (IntPtr)slot;
            return AudioStreamSlot.Detach(slot, out seq);
        }

        private bool HasReaderEnded(IAudioStream reader) => _handoff.HasEnded(reader);

        private void ReleaseBackend()
        {
            if (_source != null
                && (ReferenceEquals(_source.generator, this)
                    || (_callbackGenerator != null && ReferenceEquals(_source.generator, _callbackGenerator))))
            {
                _source.generator = null;
            }

            if (_callbackGenerator != null)
            {
                _callbackGenerator.SafeDestroySelf();
                _callbackGenerator = null;
            }

            if (_activeSlot != null)
            {
                AudioStreamSlot.Release(_activeSlot);
                _activeSlot = null;
            }
        }
    }

    /// <summary>单次播放会话独占的原生交接槽，只使用指针与基本类型，Burst 代码可直接原子读写。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    internal unsafe struct AudioStreamSlot
    {
        /// <summary>主线程用 Interlocked 写入；实时代码在置 Reading 之后用 Volatile.Read 原子获取，兼容 ARM64 弱内存序与 LLVM IR。</summary>
        [FieldOffset(0)] public IntPtr Ring;

        [FieldOffset(64)] public int Reading;
        [FieldOffset(68)] public int ReadSeq;

        /// <summary>会话持有者（端口或延迟释放队列）持有一个，每个存活的 Generator 实例各持有一个。</summary>
        [FieldOffset(72)] public int RefCount;

        /// <summary>Configure 协商得到的输出采样率。</summary>
        [FieldOffset(76)] public int OutputRate;

        /// <summary><paramref name="outputRate"/> 只是 Configure 协商前的初值。</summary>
        internal static AudioStreamSlot* Create(int outputRate)
        {
            var slot = (AudioStreamSlot*)UnsafeUtility.Malloc(sizeof(AudioStreamSlot), 64, Allocator.Persistent);
            UnsafeUtility.MemClear(slot, sizeof(AudioStreamSlot));
            slot->RefCount = 1;
            slot->OutputRate = outputRate;
            return slot;
        }

        internal static void Retain(AudioStreamSlot* slot) => Interlocked.Increment(ref slot->RefCount);

        internal static void Release(AudioStreamSlot* slot)
        {
            if (Interlocked.Decrement(ref slot->RefCount) == 0)
            {
                UnsafeUtility.Free(slot, Allocator.Persistent);
            }
        }

        internal static void Attach(AudioStreamSlot* slot, AudioRingHeader* ring)
        {
            Interlocked.Exchange(ref slot->Ring, (IntPtr)ring);
        }

        /// <summary>主线程调用，不阻塞。返回 true 表示仍有一次读取在进行。</summary>
        internal static bool Detach(AudioStreamSlot* slot, out int seq)
        {
            Interlocked.Exchange(ref slot->Ring, IntPtr.Zero);
            seq = Volatile.Read(ref slot->ReadSeq);
            return Volatile.Read(ref slot->Reading) != 0;
        }

        internal static bool HasReadEnded(AudioStreamSlot* slot, int seq)
        {
            return Volatile.Read(ref slot->Reading) == 0 || Volatile.Read(ref slot->ReadSeq) != seq;
        }

        internal static AudioRingHeader* BeginRead(AudioStreamSlot* slot)
        {
            Interlocked.Exchange(ref slot->Reading, 1);
            return (AudioRingHeader*)Volatile.Read(ref slot->Ring);
        }

        internal static void EndRead(AudioStreamSlot* slot)
        {
            Interlocked.Increment(ref slot->ReadSeq);
            Interlocked.Exchange(ref slot->Reading, 0);
        }
    }

    /// <summary>环形缓冲的实时代码：只访问原生内存，零分配；启用 Burst 时不经过托管运行时。</summary>
#if ALICIZAX_AUDIO_REALTIME_BURST
    [BurstCompile(CompileSynchronously = true)]
#endif
    internal unsafe struct RingRealtime : GeneratorInstance.IRealtime
    {
        private const int ChunkFrames = 256;

        [NativeDisableUnsafePtrRestriction] internal AudioStreamSlot* Slot;

        public bool isFinite => false;
        public bool isRealtime => AudioStreamPort.RealtimeBurst;
        public DiscreteTime? length => null;

        public void Update(UpdatedDataContext context, Pipe pipe)
        {
        }

        public GeneratorInstance.Result Process(in RealtimeContext context, Pipe pipe, ChannelBuffer buffer, GeneratorInstance.Arguments args)
        {
            int frames = buffer.frameCount;
            int channels = buffer.channelCount;
            if (Slot == null)
            {
                for (int frame = 0; frame < frames; frame++)
                {
                    for (int channel = 0; channel < channels; channel++)
                    {
                        buffer[channel, frame] = 0f;
                    }
                }

                return frames;
            }

            AudioRingHeader* ring = AudioStreamSlot.BeginRead(Slot);
#if ALICIZAX_AUDIO_REALTIME_BURST
            if (ring != null)
            {
                bool managed = false;
                MarkManaged(ref managed); // [BurstDiscard]：Burst 编译后此调用被移除
                if (managed)
                {
                    Interlocked.Exchange(ref ring->ManagedFallback, 1); // 音频线程只写标志，不输出日志
                }
            }
#endif
            int rate = Volatile.Read(ref Slot->OutputRate);
            float* chunk = stackalloc float[ChunkFrames];
            for (int offset = 0; offset < frames; offset += ChunkFrames)
            {
                int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                if (ring != null)
                {
                    AudioRing.Render(ring, chunk, count, rate);
                }
                else
                {
                    UnsafeUtility.MemClear(chunk, (long)count * sizeof(float));
                }

                for (int frame = 0; frame < count; frame++)
                {
                    for (int channel = 0; channel < channels; channel++)
                    {
                        buffer[channel, offset + frame] = chunk[frame];
                    }
                }
            }

            AudioStreamSlot.EndRead(Slot);
            return frames;
        }

#if ALICIZAX_AUDIO_REALTIME_BURST
        [BurstDiscard]
        private static void MarkManaged(ref bool managed) => managed = true;
#endif
    }

    internal unsafe struct RingControl : GeneratorInstance.IControl<RingRealtime>
    {
        internal AudioStreamSlot* Slot;

        public void Dispose(ControlContext context, ref RingRealtime realtime)
        {
            if (Slot != null)
            {
                AudioStreamSlot.Release(Slot);
                Slot = null;
            }
        }

        public void Update(ControlContext context, Pipe pipe)
        {
        }

        public Response OnMessage(ControlContext context, Pipe pipe, Message message) => Response.Unhandled;

        public void Configure(ControlContext context, ref RingRealtime realtime, in AudioFormat format,
            out GeneratorInstance.Setup setup, ref GeneratorInstance.Properties properties)
        {
            if (Slot != null)
            {
                Volatile.Write(ref Slot->OutputRate, format.sampleRate);
            }

            setup = new GeneratorInstance.Setup(AudioSpeakerMode.Mono, format.sampleRate);
        }
    }

    /// <summary>托管 <see cref="IAudioStream"/> 的实时代码：不使用 Burst，经 GCHandle 调用托管交接对象。</summary>
    internal unsafe struct CallbackRealtime : GeneratorInstance.IRealtime
    {
        private const int ChunkFrames = 256;

        internal IntPtr Handoff;
        internal int Session;

        public bool isFinite => false;
        public bool isRealtime => false;
        public DiscreteTime? length => null;

        public void Update(UpdatedDataContext context, Pipe pipe)
        {
        }

        public GeneratorInstance.Result Process(in RealtimeContext context, Pipe pipe, ChannelBuffer buffer, GeneratorInstance.Arguments args)
        {
            var handoff = (AudioStreamHandoff)GCHandle.FromIntPtr(Handoff).Target;
            int frames = buffer.frameCount;
            int channels = buffer.channelCount;
            float* chunk = stackalloc float[ChunkFrames];
            handoff.BeginManagedCallback(Session, out IAudioStream reader, out int rate);
            try
            {
                for (int offset = 0; offset < frames; offset += ChunkFrames)
                {
                    int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                    handoff.ReadManagedChunk(reader, Session, chunk, count, rate);
                    for (int frame = 0; frame < count; frame++)
                    {
                        for (int channel = 0; channel < channels; channel++)
                        {
                            buffer[channel, offset + frame] = chunk[frame];
                        }
                    }
                }
            }
            finally
            {
                handoff.EndManagedCallback();
            }

            return frames;
        }
    }

    internal struct CallbackControl : GeneratorInstance.IControl<CallbackRealtime>
    {
        internal IntPtr Handoff;

        public void Dispose(ControlContext context, ref CallbackRealtime realtime)
        {
            if (Handoff != IntPtr.Zero)
            {
                GCHandle.FromIntPtr(Handoff).Free();
                Handoff = IntPtr.Zero;
            }
        }

        public void Update(ControlContext context, Pipe pipe)
        {
        }

        public Response OnMessage(ControlContext context, Pipe pipe, Message message) => Response.Unhandled;

        public void Configure(ControlContext context, ref CallbackRealtime realtime, in AudioFormat format,
            out GeneratorInstance.Setup setup, ref GeneratorInstance.Properties properties)
        {
            if (Handoff != IntPtr.Zero && GCHandle.FromIntPtr(Handoff).Target is AudioStreamHandoff handoff)
            {
                handoff.OutputRate = format.sampleRate;
            }

            setup = new GeneratorInstance.Setup(AudioSpeakerMode.Mono, format.sampleRate);
        }
    }
}
#endif
