using System;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>流的实现后端。WebGL 上为 <see cref="None"/>。</summary>
    public enum AudioStreamBackend : byte
    {
        None = 0,
        /// <summary>载波 + OnAudioFilterRead。用于 2022.3 ~ 6.2，6.3+ 定义 ALICIZAX_AUDIO_FORCE_FILTER 时也使用。</summary>
        Filter = 1,
        /// <summary>6.3+：Scriptable Audio Pipeline 的 IAudioGenerator。</summary>
        Generator = 2
    }

    /// <summary>
    /// 当前平台与引擎版本下音频模块实际具备的能力。行为分支都读这里，业务代码中不写 <c>#if</c>。
    /// </summary>
    public readonly struct AudioCapabilities : IEquatable<AudioCapabilities>
    {
        /// <summary>能否播放 <see cref="IAudioStream"/> / <see cref="AudioStreamBuffer"/>。</summary>
        public bool Streams { get; }

        public AudioStreamBackend StreamBackend { get; }

        /// <summary>为 false 时遮挡只衰减音量，不创建低通。</summary>
        public bool LowPassOcclusion { get; }

        /// <summary>为 false 时 <see cref="AudioLoadMode.Auto"/> 一律异步加载。</summary>
        public bool SyncLoad { get; }

        /// <summary>能否播放 AudioResource（如 AudioRandomContainer，6.0+）。</summary>
        public bool Resources { get; }

        internal AudioCapabilities(bool streams, AudioStreamBackend streamBackend, bool lowPassOcclusion, bool syncLoad, bool resources)
        {
            Streams = streams;
            StreamBackend = streams ? streamBackend : AudioStreamBackend.None;
            LowPassOcclusion = lowPassOcclusion;
            SyncLoad = syncLoad;
            Resources = resources;
        }

        /// <summary>能力注入只允许降级：任何一项高于编译期能力都会抛出异常，避免声明支持而实现已被宏裁掉。</summary>
        internal static AudioCapabilities Downgrade(in AudioCapabilities requested)
        {
            AudioCapabilities compiled = AudioPlatform.CompiledCapabilities;
            if ((requested.Streams && !compiled.Streams)
                || (requested.Streams && requested.StreamBackend != compiled.StreamBackend)
                || (requested.LowPassOcclusion && !compiled.LowPassOcclusion)
                || (requested.SyncLoad && !compiled.SyncLoad)
                || (requested.Resources && !compiled.Resources))
            {
                throw new ArgumentException($"Audio capabilities can only be downgraded. Compiled: {compiled}, requested: {requested}.");
            }

            return requested;
        }

        public bool Equals(AudioCapabilities other)
        {
            return Streams == other.Streams && StreamBackend == other.StreamBackend && LowPassOcclusion == other.LowPassOcclusion
                   && SyncLoad == other.SyncLoad && Resources == other.Resources;
        }

        public override bool Equals(object obj) => obj is AudioCapabilities other && Equals(other);

        public override int GetHashCode()
        {
            return (Streams ? 1 : 0) | ((int)StreamBackend << 1) | (LowPassOcclusion ? 8 : 0) | (SyncLoad ? 16 : 0) | (Resources ? 32 : 0);
        }

        public override string ToString()
        {
            return $"Streams={Streams}({StreamBackend}) LowPass={LowPassOcclusion} SyncLoad={SyncLoad} Resources={Resources}";
        }
    }
}
