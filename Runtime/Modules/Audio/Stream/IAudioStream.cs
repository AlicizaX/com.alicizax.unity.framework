using System;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 运行时生成的单声道 PCM 流，通过 <see cref="AudioPlayDesc.Stream(AudioType, IAudioStream)"/> 播放。
    /// 混音分组、3D 衰减、遮挡、音量、淡变与抢占的规则和普通 clip 相同。
    /// 对延迟敏感的场景优先使用 <see cref="AudioStreamBuffer"/>，它的消费端不经过托管代码。
    /// </summary>
    public interface IAudioStream
    {
        /// <summary>
        /// 在音频线程上调用：按 <paramref name="sampleRate"/> 填满 <paramref name="samples"/>（单声道，-1..1，进入时已清零）。
        /// 返回 false 表示流已结束。实现中不能分配内存、不能调用 Unity API，与主线程共享的数据需自行同步。
        /// Stop 不等待正在进行的调用，但返回后不会再发起新的调用。
        /// </summary>
        bool Read(Span<float> samples, int sampleRate);
    }
}
