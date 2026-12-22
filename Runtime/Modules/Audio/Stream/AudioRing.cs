using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 环形缓冲的头部，其后紧跟 float 样本。生产者与消费者各占独立 64 字节缓存行，避免伪共享。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct AudioRingHeader
    {
        // --- 缓存行 0 (0..63)：仅生产者写入 ---
        /// <summary>仅生产者写入。</summary>
        [FieldOffset(0)] public int Write;

        /// <summary>
        /// 奇偶顺序锁版本号（偶数=一致快照，奇数=生产者正在更新控制块）。
        /// 保护 { ResetSeq, ResetFloor, FlushSeq, FlushTarget }，消费者严格在读 Write 之前获取。
        /// </summary>
        [FieldOffset(4)] public int ControlGen;

        /// <summary>生产者 Reset 单调序号。</summary>
        [FieldOffset(8)] public int ResetSeq;

        /// <summary>生产者 Reset 下界（等于触发 Reset 时的 Write）。</summary>
        [FieldOffset(12)] public int ResetFloor;

        /// <summary>生产者 FlushTail 单调序号。</summary>
        [FieldOffset(16)] public int FlushSeq;

        /// <summary>本次 FlushTail 期望消费到达的 Write 位置。</summary>
        [FieldOffset(20)] public int FlushTarget;

        /// <summary>统计：写满时丢弃的帧数，由生产者写入。</summary>
        [FieldOffset(24)] public int DroppedNewest;

        // --- 缓存行 1 (64..127)：仅消费者写入（或无消费者独占 Reset 快路径） ---
        /// <summary>仅消费者写入；延迟超限时消费者向前跳，丢弃最旧的数据。</summary>
        [FieldOffset(64)] public int Read;

        /// <summary>仅消费者写入：已实际输出到音频设备的样本帧数（自然回绕），不含延迟丢弃或 Reset 跳过。</summary>
        [FieldOffset(68)] public int ConsumedFrames;

        // --- 缓存行 2 (128..191)：原子标志与只读配置 ---
        /// <summary><see cref="AudioRing.Completed"/>、<see cref="AudioRing.Consuming"/>、<see cref="AudioRing.Drained"/>、<see cref="AudioRing.SmoothUnderrun"/>、<see cref="AudioRing.Resetting"/> 标志位，用 CAS 修改。</summary>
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

        // --- 缓存行 3 (192..255)：消费者私有状态，只由持有 Consuming（或 Resetting）的一方读写 ---
        [FieldOffset(192)] public double Phase;
        [FieldOffset(200)] public float Prev;
        [FieldOffset(204)] public float Cur;
        [FieldOffset(208)] public int Primed;
        [FieldOffset(212)] public int Underruns;
        [FieldOffset(216)] public int DroppedOldest;
        [FieldOffset(220)] public float LastSample;
        [FieldOffset(224)] public int SeenControlGen;
        [FieldOffset(228)] public int SeenResetSeq;
        [FieldOffset(232)] public int SeenFlushSeq;
        [FieldOffset(236)] public int ActiveFlushTarget;
        [FieldOffset(240)] public int Flushing;
    }

    /// <summary>
    /// 单生产者、单消费者的原生环形缓冲。只使用指针与基本类型，Burst 编译的 Generator 实时代码
    /// 与托管的 OnAudioFilterRead 共用同一份实现。
    /// <list type="bullet">
    /// <item>索引为 <c>int</c> 并允许自然回绕（ARMv7 上 long 读写不是原子的），容量为 2 的幂。</item>
    /// <item>写入方写完数据后用 <c>Volatile.Write</c> 发布索引，读取方用 <c>Volatile.Read</c> 获取。</item>
    /// <item>写满时丢弃最新数据；延迟超过上限时消费者跳过最旧的数据。</item>
    /// <item>开始播放或欠载后，先预缓冲到 PrebufferFrames 再出声；可通过 <see cref="FlushTail"/> 提前放行当前尾包。</item>
    /// </list>
    /// </summary>
    internal static unsafe class AudioRing
    {
        internal const int Completed = 1;
        internal const int Consuming = 2;
        internal const int Drained = 4;
        internal const int SmoothUnderrun = 8;
        internal const int Resetting = 16;

        internal const int HeaderSize = 256;
        private const int Alignment = 64;
        private const float Int16ToFloatScale = 1f / 32768f;
        private const float UnderrunDecayFactor = 0.85f;
        private const float UnderrunDecayEpsilon = 1e-4f;
        private const int MaxSeqlockRetries = 4;

        internal static float* Data(AudioRingHeader* ring) => (float*)((byte*)ring + HeaderSize);

        internal static int Capacity(AudioRingHeader* ring) => ring->Mask + 1;

        /// <summary>在主线程分配，返回时引用计数为 1。</summary>
        internal static AudioRingHeader* Create(int sourceRate, int capacityFrames, int prebufferFrames, int maxLatencyFrames,
            bool smoothUnderrun = false)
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
            ring->Flags = smoothUnderrun ? SmoothUnderrun : 0;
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

        /// <summary>
        /// 防止同一个缓冲被两路声源同时读取。若生产者正在执行极短的无消费者 Reset 快路径（<see cref="Resetting"/>），
        /// 短暂自旋等待其结束而非误报 <see cref="AudioPlayError.StreamAlreadyPlaying"/>。
        /// </summary>
        internal static bool TryAcquireConsumer(AudioRingHeader* ring)
        {
            var spin = new SpinWait();
            while (true)
            {
                int flags = Volatile.Read(ref ring->Flags);
                if ((flags & Consuming) != 0)
                {
                    return false;
                }

                if ((flags & Resetting) != 0)
                {
                    spin.SpinOnce();
                    continue;
                }

                if (Interlocked.CompareExchange(ref ring->Flags, flags | Consuming, flags) == flags)
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// 确认上一路消费者结束读取后调用：同步未决 Reset（保留有效未消费的 FlushTail）并复位 DSP 状态。
        /// 与 <see cref="Reset"/> 构成严格 Dekker 闭环，杜绝停止与 Reset 并发时遗留满缓冲。
        /// </summary>
        internal static void ReleaseConsumer(AudioRingHeader* ring)
        {
            int seenGen = SyncControlOnMainThread(ring);
            ResetConsumerDspState(ring);
            ClearFlag(ring, Consuming);

            // Dekker 复核：ClearFlag 的 CAS 为全屏障；若在 Sync 与 ClearFlag 之间生产者发布了 Reset 并看到 Consuming==1，
            // 这里必观察到 ControlGen 变化，短暂独占 Resetting 并落盘 Read = ResetFloor（若生产者正持有 Resetting 则它已负责落盘最新 Write，主线程绝不自旋等待）。
            if (Volatile.Read(ref ring->ControlGen) != seenGen && TryAcquireResetExclusive(ring, spinOnResetting: false))
            {
                SyncControlOnMainThread(ring);
                ResetConsumerDspState(ring);
                ClearFlag(ring, Resetting);
            }
        }

        internal static void ReleaseConsumerAndRef(AudioRingHeader* ring)
        {
            ReleaseConsumer(ring);
            Release(ring);
        }

        internal static bool HasFlag(AudioRingHeader* ring, int flag) => (Volatile.Read(ref ring->Flags) & flag) != 0;

        /// <summary>观察者线程安全读取当前积压帧数，先读 Read 再读 Write 并夹紧到 [0, Capacity]。</summary>
        internal static int BufferedFrames(AudioRingHeader* ring)
        {
            int read = Volatile.Read(ref ring->Read);
            int write = Volatile.Read(ref ring->Write);
            int buffered = write - read;
            int capacity = ring->Mask + 1;
            return buffered < 0 ? 0 : buffered > capacity ? capacity : buffered;
        }

        internal static int ConsumedFrames(AudioRingHeader* ring)
        {
            return Volatile.Read(ref ring->ConsumedFrames);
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
                Volatile.Write(ref ring->DroppedNewest, ring->DroppedNewest + (count - n));
            }

            return n;
        }

        /// <summary>将 16-bit 线性 PCM 无损缩放（× 1/32768）写入缓冲，不引入非线性失真，返回实际写入的帧数。</summary>
        internal static int WriteInt16(AudioRingHeader* ring, short* source, int count)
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

                float* dst = data + start;
                for (int i = 0; i < first; i++)
                {
                    dst[i] = source[i] * Int16ToFloatScale;
                }

                int remaining = n - first;
                if (remaining > 0)
                {
                    short* src = source + first;
                    for (int i = 0; i < remaining; i++)
                    {
                        data[i] = src[i] * Int16ToFloatScale;
                    }
                }

                Volatile.Write(ref ring->Write, write + n);
            }

            if (n < count)
            {
                Volatile.Write(ref ring->DroppedNewest, ring->DroppedNewest + (count - n));
            }

            return n;
        }

        /// <summary>
        /// 放行当前已写入但不足预缓冲水位的尾包，允许消费者不等待 PrebufferFrames 立即播完该段后重新进入预缓冲。
        /// 仅生产者线程调用。
        /// </summary>
        internal static void FlushTail(AudioRingHeader* ring)
        {
            if ((Volatile.Read(ref ring->Flags) & Completed) != 0)
            {
                return;
            }

            int write = ring->Write;
            int gen = ring->ControlGen;
            // 奇数版本号用 Interlocked.Exchange 构成全屏障，防止载荷写入重排到奇数发布之前
            Interlocked.Exchange(ref ring->ControlGen, gen + 1);
            Volatile.Write(ref ring->FlushTarget, write);
            Volatile.Write(ref ring->FlushSeq, ring->FlushSeq + 1);
            Volatile.Write(ref ring->ControlGen, gen + 2);
        }

        /// <summary>
        /// 丢弃当前积压的未读样本并重新进入预缓冲，同时撤销之前尚未生效的 <see cref="FlushTail"/>。
        /// 先通过奇偶顺序锁发布 Reset，再尝试独占快路径（<see cref="Resetting"/>）直接推进 Read，
        /// 与 <see cref="ReleaseConsumer"/> 构成严格 Dekker 闭环，彻底避免满缓冲 Stop→Reset→Write 丢包。
        /// </summary>
        internal static void Reset(AudioRingHeader* ring)
        {
            int write = ring->Write;
            int gen = ring->ControlGen;
            Interlocked.Exchange(ref ring->ControlGen, gen + 1);
            Volatile.Write(ref ring->ResetFloor, write);
            Volatile.Write(ref ring->ResetSeq, ring->ResetSeq + 1);
            Volatile.Write(ref ring->ControlGen, gen + 2);

            // 全屏障确保偶数 ControlGen 发布先于对 Consuming 标志的观察（Dekker 握手）；
            // 若主线程正在 Dekker 恢复块内短暂持有 Resetting，短暂自旋等其退出后再落盘最新 Write，彻底闭合二次 Reset 丢唤醒窗口。
            Interlocked.CompareExchange(ref ring->ControlGen, 0, 0);
            if (TryAcquireResetExclusive(ring, spinOnResetting: true))
            {
                int read = ring->Read;
                if ((int)(write - read) > 0)
                {
                    Volatile.Write(ref ring->Read, write);
                }

                ResetConsumerDspState(ring);
                ring->SeenResetSeq = ring->ResetSeq;
                ring->SeenFlushSeq = ring->FlushSeq;
                ring->ActiveFlushTarget = write;
                ring->Flushing = 0;
                ring->SeenControlGen = ring->ControlGen;
                ClearFlag(ring, Resetting);
            }
        }

        /// <summary>生产者声明不再写入，消费者读完剩余数据后流自然结束。</summary>
        internal static void Complete(AudioRingHeader* ring)
        {
            SetFlag(ring, Completed);
        }

        // ---------------- 消费者 ----------------

        /// <summary>
        /// 按 <paramref name="outputRate"/> 向 <paramref name="destination"/> 输出 <paramref name="frames"/> 个单声道样本。
        /// 采样率一致时直接拷贝，否则线性插值；没有数据的位置默认补 0，启用 <see cref="SmoothUnderrun"/> 时按指数衰减收尾。
        /// 返回 true 表示流已结束（已 Complete 且读完），并置 <see cref="Drained"/>。
        /// </summary>
        internal static bool Render(AudioRingHeader* ring, float* destination, int frames, int outputRate)
        {
            int flags = Volatile.Read(ref ring->Flags);
            bool completed = (flags & Completed) != 0;
            bool smoothUnderrun = (flags & SmoothUnderrun) != 0;
            int read = ring->Read;

            // 1. 严格先在单个奇偶顺序锁下获取完整控制快照（Reset + FlushTail），再读 Write：
            //    从数学上保证 (int)(write - read) >= 0 且 (int)(write - ActiveFlushTarget) >= 0，
            //    杜绝 Reset 误丢新数据与 FlushTail 提前读到旧 Write 造成句中静音/假欠载。
            if (Volatile.Read(ref ring->ControlGen) != ring->SeenControlGen)
            {
                if (!TryReadControlSnapshot(ring, out int gen, out int resetSeq, out int resetFloor, out int flushSeq, out int flushTarget))
                {
                    FillTail(ring, destination, 0, frames, smoothUnderrun);
                    Volatile.Write(ref ring->Read, read);
                    return false;
                }

                if (resetSeq != ring->SeenResetSeq)
                {
                    if ((int)(resetFloor - read) > 0)
                    {
                        read = resetFloor;
                    }

                    ring->Primed = 0;
                    ring->Phase = 0d;
                    ring->Prev = 0f;
                    ring->Cur = 0f;
                    ring->Flushing = 0;
                    ring->SeenResetSeq = resetSeq;
                }

                if (flushSeq != ring->SeenFlushSeq)
                {
                    ring->ActiveFlushTarget = flushTarget;
                    ring->SeenFlushSeq = flushSeq;
                    ring->Flushing = 1;
                }

                ring->SeenControlGen = gen;
            }

            // 2. 在控制快照之后读取生产者 Write 索引
            int write = Volatile.Read(ref ring->Write);
            int buffered = write - read;

            if (buffered > ring->MaxLatencyFrames)
            {
                int skipTo = write - ring->TargetFrames;
                ring->DroppedOldest += skipTo - read;
                read = skipTo;
                buffered = ring->TargetFrames;
            }

            // 3. 在 Primed==0 判断前清理已过期（<= read）的 Flush 目标，避免 Reset 前的旧 Flush 绕过新语句预缓冲；
            //    若当前已处于重采样播尾状态（Primed!=0 且 !sameRate 且 Phase<1），保留 Flushing 直到剩余小数样本播完，防止跨回调边界误记欠载。
            bool sameRate = ring->SourceRate == outputRate || outputRate <= 0;
            if (ring->Flushing != 0 && (int)(ring->ActiveFlushTarget - read) <= 0 && (ring->Primed == 0 || sameRate || ring->Phase >= 1d))
            {
                ring->Flushing = 0;
            }

            if (ring->Primed == 0)
            {
                bool flushPending = ring->Flushing != 0 && buffered > 0;
                if (buffered < ring->PrebufferFrames && !completed && !flushPending)
                {
                    FillTail(ring, destination, 0, frames, smoothUnderrun);
                    Volatile.Write(ref ring->Read, read);
                    return false;
                }

                ring->Primed = 1;
                ring->Phase = 1d;
                ring->Prev = 0f;
                ring->Cur = smoothUnderrun ? ring->LastSample : 0f;
            }

            int produced = sameRate
                ? Copy(ring, destination, frames, ref read, write)
                : AudioResampler.Linear(ring, destination, frames, ref read, write, (double)ring->SourceRate / outputRate);

            if (produced > 0)
            {
                ring->LastSample = destination[produced - 1];
                Volatile.Write(ref ring->ConsumedFrames, ring->ConsumedFrames + produced);
            }

            if (produced < frames)
            {
                FillTail(ring, destination, produced, frames - produced, smoothUnderrun);
                bool flushedOut = ring->Flushing != 0 && (int)(ring->ActiveFlushTarget - read) <= 0;
                if (flushedOut)
                {
                    ring->Flushing = 0;
                }

                if (!completed)
                {
                    // 欠载或尾包放行完毕：重新预缓冲，避免断续出声
                    ring->Primed = 0;
                    if (!flushedOut)
                    {
                        ring->Underruns++;
                    }
                }
            }
            else if (ring->Flushing != 0 && (int)(ring->ActiveFlushTarget - read) <= 0 && (sameRate || ring->Phase >= 1d))
            {
                // 仅当重采样器小数尾样本也全部播完（sameRate 或 Phase >= 1）时才结束本次 Flush，避免过早截断尾音
                ring->Flushing = 0;
                if (read == write && !completed)
                {
                    ring->Primed = 0;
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

        private static bool TryAcquireResetExclusive(AudioRingHeader* ring, bool spinOnResetting)
        {
            var spin = new SpinWait();
            while (true)
            {
                int flags = Volatile.Read(ref ring->Flags);
                if ((flags & Consuming) != 0)
                {
                    return false;
                }

                if ((flags & Resetting) != 0)
                {
                    if (!spinOnResetting)
                    {
                        return false;
                    }

                    spin.SpinOnce();
                    continue;
                }

                if (Interlocked.CompareExchange(ref ring->Flags, flags | Resetting, flags) == flags)
                {
                    return true;
                }
            }
        }

        private static void ResetConsumerDspState(AudioRingHeader* ring)
        {
            ring->Primed = 0;
            ring->Phase = 0d;
            ring->Prev = 0f;
            ring->Cur = 0f;
            ring->LastSample = 0f;
        }

        /// <summary>主线程 ReleaseConsumer 专用：等待任何正在进行的奇数顺序锁提交完成后同步 Reset，同时保留有效的未消费 FlushTail。</summary>
        private static int SyncControlOnMainThread(AudioRingHeader* ring)
        {
            var spin = new SpinWait();
            while (true)
            {
                int g1 = Volatile.Read(ref ring->ControlGen);
                if ((g1 & 1) != 0)
                {
                    spin.SpinOnce();
                    continue;
                }

                if (g1 == ring->SeenControlGen)
                {
                    if (ring->Flushing != 0 && (int)(ring->ActiveFlushTarget - ring->Read) <= 0)
                    {
                        ring->Flushing = 0;
                    }

                    return g1;
                }

                int rSeq = Volatile.Read(ref ring->ResetSeq);
                int rFloor = Volatile.Read(ref ring->ResetFloor);
                int fSeq = Volatile.Read(ref ring->FlushSeq);
                int fTarget = Volatile.Read(ref ring->FlushTarget);
                int g2 = Volatile.Read(ref ring->ControlGen);
                if (g1 != g2)
                {
                    spin.SpinOnce();
                    continue;
                }

                int read = ring->Read;
                if (rSeq != ring->SeenResetSeq)
                {
                    if ((int)(rFloor - read) > 0)
                    {
                        read = rFloor;
                        Volatile.Write(ref ring->Read, read);
                    }

                    ring->SeenResetSeq = rSeq;
                    ring->Flushing = 0;
                }

                if (fSeq != ring->SeenFlushSeq)
                {
                    ring->ActiveFlushTarget = fTarget;
                    ring->SeenFlushSeq = fSeq;
                    ring->Flushing = (int)(fTarget - read) > 0 ? 1 : 0;
                }
                else if (ring->Flushing != 0 && (int)(ring->ActiveFlushTarget - read) <= 0)
                {
                    ring->Flushing = 0;
                }

                ring->SeenControlGen = g1;
                return g1;
            }
        }

        /// <summary>音频线程 Burst 安全有界读取奇偶顺序锁快照：全程仅用 Volatile.Read（Load-Acquire 链），绝不无限自旋。</summary>
        private static bool TryReadControlSnapshot(AudioRingHeader* ring, out int gen, out int resetSeq, out int resetFloor,
            out int flushSeq, out int flushTarget)
        {
            for (int attempt = 0; attempt < MaxSeqlockRetries; attempt++)
            {
                int g1 = Volatile.Read(ref ring->ControlGen);
                if ((g1 & 1) != 0)
                {
                    continue;
                }

                int rSeq = Volatile.Read(ref ring->ResetSeq);
                int rFloor = Volatile.Read(ref ring->ResetFloor);
                int fSeq = Volatile.Read(ref ring->FlushSeq);
                int fTarget = Volatile.Read(ref ring->FlushTarget);
                int g2 = Volatile.Read(ref ring->ControlGen);
                if (g1 == g2)
                {
                    gen = g1;
                    resetSeq = rSeq;
                    resetFloor = rFloor;
                    flushSeq = fSeq;
                    flushTarget = fTarget;
                    return true;
                }
            }

            gen = ring->SeenControlGen;
            resetSeq = ring->SeenResetSeq;
            resetFloor = 0;
            flushSeq = ring->SeenFlushSeq;
            flushTarget = 0;
            return false;
        }

        private static void FillTail(AudioRingHeader* ring, float* destination, int offset, int count, bool smooth)
        {
            if (count <= 0)
            {
                return;
            }

            if (!smooth)
            {
                UnsafeUtility.MemClear(destination + offset, (long)count * sizeof(float));
                ring->LastSample = 0f;
                return;
            }

            float sample = ring->LastSample;
            if (sample == 0f)
            {
                UnsafeUtility.MemClear(destination + offset, (long)count * sizeof(float));
                return;
            }

            int i = 0;
            while (i < count)
            {
                sample *= UnderrunDecayFactor;
                if (sample < UnderrunDecayEpsilon && sample > -UnderrunDecayEpsilon)
                {
                    sample = 0f;
                    break;
                }

                destination[offset + i] = sample;
                i++;
            }

            if (i < count)
            {
                UnsafeUtility.MemClear(destination + offset + i, (long)(count - i) * sizeof(float));
            }

            ring->LastSample = sample;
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
