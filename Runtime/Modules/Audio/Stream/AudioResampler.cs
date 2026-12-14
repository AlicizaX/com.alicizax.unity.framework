namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 流的线性插值重采样。相位与相邻两个样本保存在 <see cref="AudioRingHeader"/> 中，跨回调连续。
    /// 只使用指针与基本类型，可被 Burst 编译。误差上界为 (2πf/fs)²/8，f 为信号频率，fs 为源采样率。
    /// </summary>
    internal static unsafe class AudioResampler
    {
        /// <summary>
        /// 从环形缓冲读取并插值，最多输出 <paramref name="frames"/> 个样本，输入耗尽时返回已输出的数量。
        /// <paramref name="step"/> 为源采样率与输出采样率之比。
        /// </summary>
        internal static int Linear(AudioRingHeader* ring, float* destination, int frames, ref int read, int write, double step)
        {
            float* data = AudioRing.Data(ring);
            int mask = ring->Mask;
            double phase = ring->Phase;
            float prev = ring->Prev;
            float cur = ring->Cur;
            int produced = 0;

            while (produced < frames)
            {
                while (phase >= 1d)
                {
                    if (read == write)
                    {
                        ring->Phase = phase;
                        ring->Prev = prev;
                        ring->Cur = cur;
                        return produced;
                    }

                    prev = cur;
                    cur = data[read & mask];
                    read++;
                    phase -= 1d;
                }

                destination[produced++] = prev + (cur - prev) * (float)phase;
                phase += step;
            }

            ring->Phase = phase;
            ring->Prev = prev;
            ring->Cur = cur;
            return produced;
        }
    }
}
