using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频服务。播放统一走 <see cref="TryPlay"/>，常用写法见 <see cref="AudioServiceExtensions"/>；
    /// 音量、静音、暂停按总线管理；按地址播放的资源由服务缓存。只能在主线程调用。
    /// </summary>
    public interface IAudioService : IService
    {
        /// <summary>当前平台与引擎版本实际具备的能力。</summary>
        AudioCapabilities Capabilities { get; }

        /// <summary>Master 总线，对应 <c>AudioListener.volume</c> 与 <c>AudioListener.pause</c>。</summary>
        IAudioBus Master { get; }

        /// <summary>设置遮挡检测和距离触发使用的监听器，传 null 解除绑定。不会启用或禁用组件。</summary>
        void SetListener(AudioListener listener);

        /// <summary>设置音频输出自动恢复看门狗的外部门控，传 null 移除门控。</summary>
        void SetOutputResetGuard(IAudioOutputResetGuard guard);

        IAudioBus Bus(AudioType type);

        bool TryPlay(in AudioPlayDesc desc, out AudioHandle handle, out AudioPlayError error);

        /// <summary>句柄已失效时返回 false。</summary>
        bool Stop(AudioHandle handle, AudioFade fade = default);

        bool SetVolume(AudioHandle handle, float volume, float fadeSeconds = 0f);

        bool SetPaused(AudioHandle handle, bool paused);

        /// <summary>
        /// 原地更新正在播放声源的跟随目标与本地偏移，不中断音频或重新占用声源；
        /// 句柄失效或 <paramref name="target"/> 为 null 时返回 false。
        /// </summary>
        bool SetFollowTarget(AudioHandle handle, Transform target, Vector3 offset = default);

        AudioPlaybackState GetState(AudioHandle handle);

        /// <summary>播放结束时完成，包括自然结束、Stop、被抢占和服务释放；句柄已失效时立即完成。</summary>
        UniTask WaitForEndAsync(AudioHandle handle, CancellationToken cancellationToken = default);

        /// <summary>
        /// 预加载地址对应的资源，返回调用结束时是否已可播放。
        /// 支持同步加载的平台上当场加载；WebGL 上只发起异步加载，未缓存时返回 false。
        /// </summary>
        bool Preload(string address, AudioCachePolicy policy = AudioCachePolicy.Ttl);

        /// <summary>异步预加载，完成时返回是否成功。取消只结束这次等待，不取消加载本身。</summary>
        UniTask<bool> PreloadAsync(string address, AudioCachePolicy policy = AudioCachePolicy.Ttl, CancellationToken cancellationToken = default);

        /// <summary>卸载未被使用的资源。<paramref name="force"/> 时连同只有预加载等待者的条目一起取消，正在播放的资源始终保留。</summary>
        bool Unload(string address, bool force = false);

        /// <summary>清空未被使用的缓存；<paramref name="force"/> 时 Pin 的条目也一并清除。</summary>
        void ClearCache(bool force = false);
    }
}
