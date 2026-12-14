namespace AlicizaX.Audio.Runtime
{
    /// <summary>音频分类，每个分类对应一条总线（<see cref="IAudioService.Bus"/>）与一个 Mixer 分组。</summary>
    public enum AudioType
    {
        Sound = 0,
        UISound = 1,
        Music = 2,
        Voice = 3,
        Ambient = 4
    }

    internal static class AudioTypes
    {
        /// <summary>分类数量。</summary>
        internal const int Count = 5;
    }
}
