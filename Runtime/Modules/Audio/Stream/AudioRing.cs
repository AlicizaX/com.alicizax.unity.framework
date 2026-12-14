using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 环形缓冲的头部，其后紧跟 float 样本。生产者与消费者各占一条 64 字节缓存行，避免伪共享。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct AudioRingHeader
    {
        /// <summary>仅生产者写入。</summary>
        [FieldOffset(0)] public int Write;

        /// <summary>仅消费者写入；延迟超限时消费者向前跳，丢弃最旧的数据。</summary>
        [FieldOffset(64)] public int Read;

        /// <summary><see cref="AudioRing.Completed"/>、<see cref="AudioRing.Consuming"/>、<see cref="AudioRing.Drained"/> 标志位，用 CAS 修改。</summary>
        [FieldOffset(128)] public int Flags;

        /// <summary><see cref="AudioStreamBuffer"/> 持有一个，正在播放的声源各持有一个。</summary>
        [FieldOffset(132)] public int RefCount;

        [FieldOffset(136)] public int Mask;
        [FieldOffset(140)] public int SourceRate;
        [FieldOffset(144)] public int PrebufferFrames;
        [FieldOffset(148)] public int MaxLatencyFrames;
        [FieldOffset(152)] public int TargetFrames;

        /// <summary>诊断：标记了 Burst 的实时代码以托管方式执行。</summary>
        [FieldOffset(156)] public int ManagedFallback;

        /// <summary>统计：写满时丢弃的帧数，由生产者写入。</summary>
        [FieldOffset(160)] public int DroppedNewest;

        // 消费者私有状态（重采样相位、预缓冲标志），只由持有 Consuming 的消费者读写
        [FieldOffset(192)] public double Phase;
        [FieldOffset(200)] public float Prev;
        [FieldOffset(204)] public float Cur;
        [FieldOffset(208)] public int Primed;
        [FieldOffset(212)] public int Underruns;
        [FieldOffset(216)] public int DroppedOldest;
    }

    /// <summary>
    /// 单生产者、单消费者的原生环形缓冲。只使用指针与基本类型，Burst 编译的 Generator 实时代码
    /// 与托管的 OnAudioFilterRead 共用同一份实现。
    /// <list type="bullet">
    /// <item>索引为 <c>int</c> 并允许自然回绕（ARMv7 上 long 读写不是原子的），容量为 2 的幂。</item>
    /// <item>写入方写完数据后用 <c>Volatile.Write</c> 发布索引，读取方用 <c>Volatile.Read</c> 获取。</item>
    /// <item>写满时丢弃最新数据；延迟超过上限时消费者跳过最旧的数据。</item>
    /// <item>开始播放或欠载后，先预缓冲到 PrebufferFrames 再出声。</item>
    /// </list>
    /// </summary>
    internal static unsafe class AudioRing
    {
        internal const int Completed = 1;
        internal const int Consuming = 2;
        internal const int Drained = 4;

        internal const int HeaderSize = 256;
        private const int Alignment = 64;

        internal static float* Data(AudioRingHeader* ring) => (float*)((byte*)ring + HeaderSize);

        internal static int Capacity(AudioRingHeader* ring) => ring->Mask + 1;

        /// <summary>在主线程分配，返回时引用计数为 1。</summary>
        internal static AudioRingHeader* Create(int sourceRate, int capacityFrames, int prebufferFrames, int maxLatencyFrames)
        {
            int capacity = NextPowerOfTwo(capacityFrames < 64 ? 64 : capacityFrames);
            long bytes = HeaderSize + (long)capacity * sizeof(float);
            var ring = (AudioRingHeader*)UnsafeUtility.Malloc(bytes, Alignment, Allocator.Persistent);
            UnsafeUtility.MemClear(ring, HeaderSize);
            ring->Mask = capacity - 1;
            ring->SourceRate = sourceRate;
            ring->PrebufferFrames = Clamp(prebufferFrames, 0, capacity >> 1);
            ring->MaxLatencyFrames = Clamp(maxLatencyFrames, ring->PrebufferFrames + 1, capacity - 1);
            ring->TargetFrames = ring->PrebufferFrames;
            ring->RefCount = 1;
            return ring;
        }

        internal static void Retain(AudioRingHeader* ring)
        {
            Interlocked.Increment(ref ring->RefCount);
        }

        /// <summary>最后一个持有者释放时回收内存。可能在主线程或终结器线程上调用。</summary>
        internal static void Release(AudioRingHeader* ring)
        {
            if (Interlocked.Decrement(ref ring->RefCount) == 0)
            {
                UnsafeUtility.Free(ring, Allocator.Persistent);
            }
        }

        /// <summary>防止同一个缓冲被两路声源同时读取。</summary>
        internal static bool TryAcquireConsumer(AudioRingHeader* ring)
        {
            while (true)
            {
                int flags = Volatile.Read(ref ring->Flags);
                if ((flags & Consuming) != 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref ring->Flags, flags | Consuming, flags) == flags)
                {
                    return true;
                }
            }
        }

        /// <summary>确认上一路消费者结束读取后调用：重置消费者状态，下一路消费者重新预缓冲。</summary>
        internal static void ReleaseConsumer(AudioRingHeader* ring)
        {
            ring->Primed = 0;
            ring->Phase = 0d;
            ring->Prev = 0f;
            ring->Cur = 0f;
            ClearFlag(ring, Consuming);
        }

        internal static void ReleaseConsumerAndRef(AudioRingHeader* ring)
        {
            ReleaseConsumer(ring);
            Release(ring);
        }

        internal static bool HasFlag(AudioRingHeader* ring, int flag) => (Volatile.Read(ref ring->Flags) & flag) != 0;

        internal static int BufferedFrames(AudioRingHeader* ring)
        {
            return Volatile.Read(ref ring->Write) - Volatile.Read(ref ring->Read);
        }

        // ---------------- 生产者 ----------------

        /// <summary>写入最多 <paramref name="count"/> 帧，返回实际写入的帧数；写满时丢弃多出的部分。</summary>
        internal static int Write(AudioRingHeader* ring, float* source, int count)
        {
            if (count <= 0 || (Volatile.Read(ref ring->Flags) & Completed) != 0)
            {
                return 0;
            }

            int capacity = ring->Mask + 1;
            int write = ring->Write;
            int free = capacity - (write - Volatile.Read(ref ring->Read));
            int n = count < free ? count : free;
            if (n > 0)
            {
                float* data = Data(ring);
                int start = write & ring->Mask;
                int first = capacity - start;
                if (first > n)
                {
                    first = n;
                }

                UnsafeUtility.MemCpy(data + start, source, (long)first * sizeof(float));
                if (n > first)
                {
                    UnsafeUtility.MemCpy(data, source + first, (long)(n - first) * sizeof(float));
                }

                Volatile.Write(ref ring->Write, write + n);
            }

            if (n < count)
            {
                Interlocked.Add(ref ring->DroppedNewest, count - n);
            }

            return n;
        }

        /// <summary>生产者声明不再写入，消费者读完剩余数据后流自然结束。</summary>
        internal static void Complete(AudioRingHeader* ring)
        {
            SetFlag(ring, Completed);
        }

        // ---------------- 消费者 ----------------

        /// <summary>
        /// 按 <paramref name="outputRate"/> 向 <paramref name="destination"/> 输出 <paramref name="frames"/> 个单声道样本。
        /// 采样率一致时直接拷贝，否则线性插值；没有数据的位置输出 0。
        /// 返回 true 表示流已结束（已 Complete 且读完），并置 <see cref="Drained"/>。
        /// </summary>
        internal static bool Render(AudioRingHeader* ring, float* destination, int frames, int outputRate)
        {
            int write = Volatile.Read(ref ring->Write);
            int read = ring->Read;
            bool completed = (Volatile.Read(ref ring->Flags) & Completed) != 0;
            int buffered = write - read;

            if (buffered > ring->MaxLatencyFrames)
            {
                int skipTo = write - ring->TargetFrames;
                ring->DroppedOldest += skipTo - read;
                read = skipTo;
                buffered = ring->TargetFrames;
            }

            if (ring->Primed == 0)
            {
                if (buffered < ring->PrebufferFrames && !completed)
                {
                    UnsafeUtility.MemClear(destination, (long)frames * sizeof(float));
                    Volatile.Write(ref ring->Read, read);
                    return false;
                }

                ring->Primed = 1;
                ring->Phase = 1d;
                ring->Prev = 0f;
                ring->Cur = 0f;
            }

            int produced = ring->SourceRate == outputRate || outputRate <= 0
                ? Copy(ring, destination, frames, ref read, write)
                : AudioResampler.Linear(ring, destination, frames, ref read, write, (double)ring->SourceRate / outputRate);

            if (produced < frames)
            {
                UnsafeUtility.MemClear(destination + produced, (long)(frames - produced) * sizeof(float));
                if (!completed)
                {
                    // 欠载：重新预缓冲，避免断续出声
                    ring->Primed = 0;
                    ring->Underruns++;
                }
            }

            Volatile.Write(ref ring->Read, read);
            if (completed && read == write && produced < frames)
            {
                SetFlag(ring, Drained);
                return true;
            }

            return false;
        }

        private static int Copy(AudioRingHeader* ring, float* destination, int frames, ref int read, int write)
        {
            int available = write - read;
            int n = frames < available ? frames : available;
            if (n <= 0)
            {
                return 0;
            }

            int capacity = ring->Mask + 1;
            int start = read & ring->Mask;
            int first = capacity - start;
            if (first > n)
            {
                first = n;
            }

            float* data = Data(ring);
            UnsafeUtility.MemCpy(destination, data + start, (long)first * sizeof(float));
            if (n > first)
            {
                UnsafeUtility.MemCpy(destination + first, data, (long)(n - first) * sizeof(float));
            }

            read += n;
            return n;
        }

        private static void SetFlag(AudioRingHeader* ring, int flag)
        {
            while (true)
            {
                int flags = Volatile.Read(ref ring->Flags);
                if ((flags & flag) == flag || Interlocked.CompareExchange(ref ring->Flags, flags | flag, flags) == flags)
                {
                    return;
                }
            }
        }

        private static void ClearFlag(AudioRingHeader* ring, int flag)
        {
            while (true)
            {
                int flags = Volatile.Read(ref ring->Flags);
                if ((flags & flag) == 0 || Interlocked.CompareExchange(ref ring->Flags, flags & ~flag, flags) == flags)
                {
                    return;
                }
            }
        }

        private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

        internal static int NextPowerOfTwo(int value)
        {
            value--;
            value |= value >> 1;
            value |= value >> 2;
            value |= value >> 4;
            value |= value >> 8;
            value |= value >> 16;
            return value + 1;
        }
    }
}
