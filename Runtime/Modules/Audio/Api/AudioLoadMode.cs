namespace AlicizaX.Audio.Runtime
{
    /// <summary>地址的加载方式。</summary>
    public enum AudioLoadMode : byte
    {
        /// <summary>优先同步加载，未缓存的地址当帧出声；平台不支持同步加载（WebGL）时改为异步。</summary>
        Auto = 0,
        /// <summary>总是异步：句柄先处于 <see cref="AudioPlaybackState.Loading"/>，加载完成后开始播放。</summary>
        Async = 1
    }
}
