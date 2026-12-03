using System;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 运行时生成的单声道 PCM 流（网络语音、程序合成音等），交给
    /// <see cref="IAudioService.PlayFollow(AudioType, IAudioStream, UnityEngine.Transform, in UnityEngine.Vector3, float, in AudioSpatialOptions, in AudioPlayOptions)"/> 播放。
    /// 混音分组、3D 衰减与声像、遮挡、音量与淡入淡出、抢占都和普通 clip 一样生效，额外延迟只有一个 DSP 缓冲。
    /// </summary>
    public interface IAudioStream
    {
        /// <summary>
        /// 在音频线程调用：按 <paramref name="sampleRate"/> 写满 <paramref name="samples"/>（单声道，-1..1），没有数据的位置保持 0。
        /// 不能分配内存，不能调用 Unity API，和主线程共享的数据自己加锁。播放句柄停止后不会再被调用。
        /// </summary>
        void Read(Span<float> samples, int sampleRate);
    }
}
