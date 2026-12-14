namespace AlicizaX.Audio.Runtime
{
    /// <summary><see cref="IAudioService.TryPlay"/> 失败的原因。诊断构建中同一原因每秒最多记录一条日志。</summary>
    public enum AudioPlayError : byte
    {
        None = 0,
        /// <summary>服务已释放。</summary>
        ServiceDisposed,
        /// <summary>分类越界。</summary>
        InvalidType,
        /// <summary>来源为空：clip、地址或流为空，或缓冲已释放。</summary>
        InvalidPayload,
        /// <summary>参数非法：音高不在 (0, 3]、音量不是有限数、跟随目标为空等。检查构建中同时触发断言。</summary>
        InvalidArgument,
        /// <summary>分类或 Master 总线的 <see cref="IAudioBus.Enabled"/> 为 false。</summary>
        BusDisabled,
        /// <summary>声源池已满，且没有优先级更低的声源可抢占。</summary>
        NoVoice,
        /// <summary>地址缓存已满，且没有可淘汰的条目。</summary>
        CacheFull,
        /// <summary>同步加载失败（地址不存在或资源不是 AudioClip）。异步加载失败时句柄直接结束。</summary>
        LoadFailed,
        /// <summary>平台不支持流（WebGL）。</summary>
        StreamsNotSupported,
        /// <summary>该分类的 MaxStreamCount 为 0。</summary>
        StreamVoicesDisabled,
        /// <summary>同一个缓冲已在播放，或上一路声源尚未完全释放。</summary>
        StreamAlreadyPlaying,
        /// <summary>当前版本或平台不支持 AudioResource。</summary>
        ResourceNotSupported,
        /// <summary>仅 WebGL：浏览器尚未允许出声，一次性音效被拒绝。</summary>
        OutputSuspended
    }
}
