namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 停止时的淡出方式。<c>default</c> 即 <see cref="Immediate"/>，也可以直接传入秒数。
    /// </summary>
    public readonly struct AudioFade
    {
        private const float PlayDefaultMarker = -1f;
        private readonly float _seconds;

        private AudioFade(float seconds)
        {
            _seconds = seconds;
        }

        /// <summary>立即停止。</summary>
        public static AudioFade Immediate => default;

        /// <summary>使用播放时 <see cref="AudioPlayDesc.WithFade"/> 指定的时长，未指定时为 0.15 秒。</summary>
        public static AudioFade PlayDefault => new AudioFade(PlayDefaultMarker);

        public static AudioFade Seconds(float seconds) => new AudioFade(seconds > 0f ? seconds : 0f);

        public static implicit operator AudioFade(float seconds) => Seconds(seconds);

        public bool IsImmediate => _seconds == 0f;

        internal float Resolve(float playFadeOutSeconds) => _seconds < 0f ? playFadeOutSeconds : _seconds;

        public override string ToString() => _seconds < 0f ? "PlayDefault" : _seconds == 0f ? "Immediate" : _seconds + "s";
    }
}
