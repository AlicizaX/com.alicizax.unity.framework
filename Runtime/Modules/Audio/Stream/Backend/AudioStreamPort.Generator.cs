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
    /// <item>环形缓冲走 <see cref="RingRealtime"/>：只访问原生内存，启用 Burst 时由 Burst 编译，否则托管执行。</item>
    /// <item>托管 <see cref="IAudioStream"/> 走 <see cref="CallbackRealtime"/>：经 GCHandle 调用托管代码，不使用 Burst。</item>
    /// </list>
    /// 交接状态放在端口持有的原生 <see cref="AudioStreamSlot"/> 中，协议与 Filter 后端相同；
    /// 实例只持有槽位的引用，Unity 何时释放实例不影响环形缓冲的归属。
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
        private AudioStreamSlot* _slot;

        public bool isFinite => false;
        public bool isRealtime => false;
        public DiscreteTime? length => null;

        internal static AudioStreamPort Create(AudioSource source, AudioClip carrier, AudioPlatform platform)
        {
            AudioStreamPort port = source.gameObject.AddComponent<AudioStreamPort>();
            port._slot = AudioStreamSlot.Create(platform.OutputSampleRate);
            source.generator = port;
            return port;
        }

        public GeneratorInstance CreateInstance(ControlContext context, AudioFormat? nestedConfiguration, GeneratorCreationParameters creationParameters)
        {
            if (_attachedReader != null)
            {
                IntPtr handle = GCHandle.ToIntPtr(GCHandle.Alloc(_handoff));
                return context.AllocateGenerator(new CallbackRealtime { Handoff = handle }, new CallbackControl { Handoff = handle },
                    nestedConfiguration, creationParameters);
            }

            AudioStreamSlot.Retain(_slot);
            return context.AllocateGenerator(new RingRealtime { Slot = _slot }, new RingControl { Slot = _slot },
                nestedConfiguration, creationParameters);
        }

        /// <summary>只有环形缓冲需要延迟释放，Generator 后端的环形缓冲总是经由槽位交接。</summary>
        internal bool HasReadEnded(int seq) => AudioStreamSlot.HasReadEnded(_slot, seq);

        internal void OnAudioReset(int outputSampleRate)
        {
            // 设备切换后 Unity 会重新调用 Configure 协商格式，这里无需处理
        }

        private void AttachBackend(AudioRingHeader* ring) => AudioStreamSlot.Attach(_slot, ring);

        private void AttachBackend(IAudioStream reader) => _handoff.Attach(reader);

        private bool DetachBackend(out int seq)
        {
            // 托管流没有原生内存，正在进行的 Read 自然结束即可
            _handoff.Detach(out _);
            return AudioStreamSlot.Detach(_slot, out seq);
        }

        private bool HasReaderEnded(IAudioStream reader) => _handoff.HasEnded(reader);

        private void ReleaseBackend()
        {
            if (_slot != null)
            {
                AudioStreamSlot.Release(_slot);
                _slot = null;
            }
        }
    }

    /// <summary>端口与 Generator 实例之间的原生交接槽，只使用指针与基本类型，Burst 代码可直接读写。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    internal unsafe struct AudioStreamSlot
    {
        /// <summary>主线程用 Interlocked 写入；实时代码在置 Reading 之后读取，指针宽度的对齐读写是原子的。</summary>
        [FieldOffset(0)] public IntPtr Ring;

        [FieldOffset(64)] public int Reading;
        [FieldOffset(68)] public int ReadSeq;

        /// <summary>端口持有一个，每个存活的 Generator 实例各持有一个。</summary>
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
            return (AudioRingHeader*)slot->Ring;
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
        public bool isRealtime => false;
        public DiscreteTime? length => null;

        public void Update(UpdatedDataContext context, Pipe pipe)
        {
        }

        public GeneratorInstance.Result Process(in RealtimeContext context, Pipe pipe, ChannelBuffer buffer, GeneratorInstance.Arguments args)
        {
            int frames = buffer.frameCount;
            int channels = buffer.channelCount;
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

        public void Dispose(ControlContext context, ref RingRealtime realtime) => AudioStreamSlot.Release(Slot);

        public void Update(ControlContext context, Pipe pipe)
        {
        }

        public Response OnMessage(ControlContext context, Pipe pipe, Message message) => Response.Unhandled;

        public void Configure(ControlContext context, ref RingRealtime realtime, in AudioFormat format,
            out GeneratorInstance.Setup setup, ref GeneratorInstance.Properties properties)
        {
            Volatile.Write(ref Slot->OutputRate, format.sampleRate);
            setup = new GeneratorInstance.Setup(AudioSpeakerMode.Mono, format.sampleRate);
        }
    }

    /// <summary>托管 <see cref="IAudioStream"/> 的实时代码：不使用 Burst，经 GCHandle 调用托管交接对象。</summary>
    internal unsafe struct CallbackRealtime : GeneratorInstance.IRealtime
    {
        private const int ChunkFrames = 256;

        internal IntPtr Handoff;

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
            for (int offset = 0; offset < frames; offset += ChunkFrames)
            {
                int count = frames - offset < ChunkFrames ? frames - offset : ChunkFrames;
                handoff.Render(chunk, count);
                for (int frame = 0; frame < count; frame++)
                {
                    for (int channel = 0; channel < channels; channel++)
                    {
                        buffer[channel, offset + frame] = chunk[frame];
                    }
                }
            }

            return frames;
        }
    }

    internal struct CallbackControl : GeneratorInstance.IControl<CallbackRealtime>
    {
        internal IntPtr Handoff;

        public void Dispose(ControlContext context, ref CallbackRealtime realtime) => GCHandle.FromIntPtr(Handoff).Free();

        public void Update(ControlContext context, Pipe pipe)
        {
        }

        public Response OnMessage(ControlContext context, Pipe pipe, Message message) => Response.Unhandled;

        public void Configure(ControlContext context, ref CallbackRealtime realtime, in AudioFormat format,
            out GeneratorInstance.Setup setup, ref GeneratorInstance.Properties properties)
        {
            ((AudioStreamHandoff)GCHandle.FromIntPtr(Handoff).Target).OutputRate = format.sampleRate;
            setup = new GeneratorInstance.Setup(AudioSpeakerMode.Mono, format.sampleRate);
        }
    }
}
#endif
