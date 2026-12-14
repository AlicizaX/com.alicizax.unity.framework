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
        // 当前持有的流。持有环形缓冲时同时占有一个引用计数与 Consuming 标志。
        private AudioRingHeader* _attachedRing;
        private IAudioStream _attachedReader;

        // 延迟释放队列中引用本端口的条目数，归零后才能释放后端的原生状态
        private int _pendingReleases;
        private bool _destroyed;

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

        /// <summary>主线程调用，不阻塞。仍有读取在进行时，环形缓冲交给 <paramref name="releaseQueue"/> 延迟释放。</summary>
        internal void Detach(AudioStreamReleaseQueue releaseQueue)
        {
            if (!IsAttached)
            {
                return;
            }

            AudioRingHeader* ring = _attachedRing;
            _attachedRing = null;
            _attachedReader = null;
            bool reading = DetachBackend(out int seq);
            if (ring == null)
            {
                return;
            }

            if (reading && releaseQueue != null)
            {
                _pendingReleases++;
                releaseQueue.Add(this, ring, seq);
            }
            else if (!reading)
            {
                AudioRing.ReleaseConsumerAndRef(ring);
            }
        }

        /// <summary>延迟释放队列已释放本端口的一个环形缓冲。</summary>
        internal void OnDeferredReleaseDone()
        {
            if (--_pendingReleases == 0 && _destroyed)
            {
                ReleaseBackend();
            }
        }

        private void OnDestroy()
        {
            // 正常情况下销毁前已 Detach；若读取仍在进行，放弃这块环形缓冲而不冒险释放
            Detach(null);
            _destroyed = true;
            if (_pendingReleases == 0)
            {
                ReleaseBackend();
            }
        }
    }
}
