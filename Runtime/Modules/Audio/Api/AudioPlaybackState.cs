namespace AlicizaX.Audio.Runtime
{
    /// <summary>句柄的播放状态。播完、被停止、被抢占或服务释放后为 <see cref="None"/>。</summary>
    public enum AudioPlaybackState : byte
    {
        None = 0,
        /// <summary>地址正在异步加载，加载完成后开始播放。</summary>
        Loading,
        Playing,
        /// <summary>句柄、总线或 Master 被暂停。</summary>
        Paused,
        /// <summary>正在淡出，淡出结束后变为 <see cref="None"/>。</summary>
        Stopping
    }
}
