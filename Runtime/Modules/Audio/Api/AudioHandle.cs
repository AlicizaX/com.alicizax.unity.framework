using System;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 一次播放的句柄，由槽位索引与世代组成。声源回收后句柄自动失效，旧句柄不会指向新的播放；
    /// 世代在进程内唯一，服务重建后旧句柄同样无效。
    /// </summary>
    public readonly struct AudioHandle : IEquatable<AudioHandle>
    {
        internal readonly ulong Value;

        internal AudioHandle(ulong value)
        {
            Value = value;
        }

        public static AudioHandle None => default;

        /// <summary>非空句柄，只表示播放曾成功发起；是否仍在播放请查询 <see cref="IAudioService.GetState"/>。</summary>
        public bool IsValid => Value != 0UL;

        public bool Equals(AudioHandle other) => Value == other.Value;

        public override bool Equals(object obj) => obj is AudioHandle other && Value == other.Value;

        public override int GetHashCode() => Value.GetHashCode();

        public static bool operator ==(AudioHandle left, AudioHandle right) => left.Value == right.Value;

        public static bool operator !=(AudioHandle left, AudioHandle right) => left.Value != right.Value;

        public override string ToString() => Value == 0UL ? "AudioHandle(None)" : "AudioHandle(" + Value + ")";
    }
}
