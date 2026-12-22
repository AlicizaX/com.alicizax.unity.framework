namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频输出自动恢复看门狗的外部门控。业务层可注入自定义策略（例如检测到无可用渲染端点或蓝牙通话 SCO 独占期时暂缓重置），
    /// 避免在底层不可恢复窗口内触发无意义的 <c>AudioSettings.Reset</c>。
    /// </summary>
    public interface IAudioOutputResetGuard
    {
        /// <summary>返回 true 表示当前允许框架尝试重置音频输出设备。</summary>
        bool CanAttemptReset();
    }
}
