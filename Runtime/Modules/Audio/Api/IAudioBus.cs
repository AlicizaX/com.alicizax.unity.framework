namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频总线：Master（<see cref="IAudioService.Master"/>，作用于 <c>AudioListener</c>）
    /// 或分类总线（<see cref="IAudioService.Bus"/>，作用于 Mixer 暴露的音量参数）。
    /// </summary>
    public interface IAudioBus
    {
        /// <summary>线性音量 0..1。设置时会取消正在进行的 <see cref="FadeVolume"/>。</summary>
        float Volume { get; set; }

        /// <summary>按真实时间把音量淡变到 <paramref name="target"/>，终点值精确。</summary>
        void FadeVolume(float target, float seconds);

        /// <summary>静音但照常播放。</summary>
        bool Muted { get; set; }

        /// <summary>为 false 时停止全部声音，新的播放返回 <see cref="AudioPlayError.BusDisabled"/>。</summary>
        bool Enabled { get; set; }

        /// <summary>暂停总线上的全部声源；暂停期间新的播放以暂停状态开始，淡变冻结。</summary>
        bool Paused { get; set; }

        void StopAll(AudioFade fade = default);

        /// <summary>预先创建声源。平台不支持流或没有流通道时忽略 <paramref name="streamVoices"/>。</summary>
        void Prewarm(int clipVoices, int streamVoices = 0);
    }
}
