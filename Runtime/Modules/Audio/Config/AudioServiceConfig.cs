using System;

namespace AlicizaX.Audio.Runtime
{
    [Serializable]
    public sealed class AudioServiceConfig
    {
        public const int DefaultClipCacheCapacity = 128;
        public const float DefaultClipCacheTtl = 30f;
        public const AudioCachePolicy DefaultCachePolicy = AudioCachePolicy.Ttl;

        public int ClipCacheCapacity = DefaultClipCacheCapacity;
        public float ClipCacheTtl = DefaultClipCacheTtl;
        public AudioCachePolicy DefaultClipCachePolicy = DefaultCachePolicy;

        /// <summary>
        /// 仅 Android / iOS 真机：Master 静音或音量为 0 时停止音频输出线程以省电，恢复时重新启动。
        /// 停止期间音频与游戏逻辑不同步，默认关闭。
        /// </summary>
        public bool StopMobileOutputWhenSilent = false;
    }
}
