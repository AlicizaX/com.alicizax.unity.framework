using System;
using System.Threading;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 流声源上的端口组件，只挂在流声源上，clip 声源没有额外开销。
    /// 文件名须与类名一致，Unity 才能找到对应的 MonoScript；各后端按宏拆分在互斥的 partial 文件中：
    /// <list type="bullet">
    /// <item><c>AudioStreamPort.Filter.cs</c>：载波 + OnAudioFilterRead。</item>
    /// <item><c>AudioStreamPort.Generator.cs</c>：6.3+ 的 IAudioGenerator，实时代码可选 Burst。</item>
    /// <item><c>AudioStreamPort.Unsupported.cs</c>：WebGL，调用即抛出 PlatformNotSupportedException。</item>
    /// </list>
    /// </summary>
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    internal sealed unsafe partial class AudioStreamPort : MonoBehaviour
    {
        // 宿主声源缓存，供后端在切换流类型或设备重置后重绑 carrier/generator
        private AudioSource _source;

        // 当前持有的流。持有环形缓冲时同时占有一个引用计数与 Consuming 标志。
        private AudioRingHeader* _attachedRing;
        private IAudioStream _attachedReader;

        internal bool IsAttached => _attachedRing != null || _attachedReader != null;

        /// <summary>流已结束：环形缓冲已 Complete 且读完，或托管流的 Read 返回 false。</summary>
        internal bool Ended => _attachedRing != null
            ? AudioRing.HasFlag(_attachedRing, AudioRing.Drained)
            : _attachedReader != null && HasReaderEnded(_attachedReader);

        /// <summary>Generator 实时代码标记了 Burst 却以托管方式执行。</summary>
        internal bool ManagedFallback => _attachedRing != null && Volatile.Read(ref _attachedRing->ManagedFallback) != 0;

        /// <summary>调用方已占有 Consuming 标志；这里再持有一个引用，直到 Detach 后确认没有读取在进行。</summary>
        internal void Attach(AudioRingHeader* ring)
        {
            AudioRing.Retain(ring);
            _attachedRing = ring;
            AttachBackend(ring);
        }

        internal void Attach(IAudioStream reader)
        {
            _attachedReader = reader;
            AttachBackend(reader);
        }

        /// <summary>主线程调用，不阻塞。仍有读取在进行时，环形缓冲与交接槽令牌一并交给 <paramref name="releaseQueue"/> 延迟释放。</summary>
        internal void Detach(AudioStreamReleaseQueue releaseQueue)
        {
            if (!IsAttached)
            {
                return;
            }

            AudioRingHeader* ring = _attachedRing;
            _attachedRing = null;
            _attachedReader = null;
            bool reading = DetachBackend(out IntPtr releaseToken, out int seq);
            if (ring == null)
            {
                if (releaseToken != IntPtr.Zero)
                {
                    ReleaseDetachToken(releaseToken);
                }

                return;
            }

            if (reading && releaseQueue != null)
            {
                releaseQueue.Add(this, releaseToken, ring, seq);
            }
            else if (!reading)
            {
                AudioRing.ReleaseConsumerAndRef(ring);
                if (releaseToken != IntPtr.Zero)
                {
                    ReleaseDetachToken(releaseToken);
                }
            }
            else if (releaseToken != IntPtr.Zero)
            {
                // OnDestroy 兜底且读取仍在进行：放弃 ring 以免 UAF，仍释放主线程对交接槽的引用（随实例销毁回收）
                ReleaseDetachToken(releaseToken);
            }
        }

        private void OnDestroy()
        {
            // 正常情况下销毁前已 Detach；交接槽与延迟释放队列完全解耦，此处可无条件释放后端资源，避免超时泄漏
            Detach(null);
            ReleaseBackend();
        }
    }
}
