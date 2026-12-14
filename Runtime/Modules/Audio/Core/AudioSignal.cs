using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// <see cref="IAudioService.PreloadAsync"/> 与 <see cref="IAudioService.WaitForEndAsync"/> 的一次等待。
    /// 每个等待者只分配这一个对象，完成时零分配；按 UniTask 约定只能 await 一次。
    /// 不做池化：调用方可能永远不 await，池化后找不到确定的归还时机。
    /// 完成在主线程，取消可能来自任意线程，二者由内部原子状态决出唯一结果。
    /// </summary>
    internal sealed class AudioSignal : IUniTaskSource<bool>
    {
        private static readonly Action<object> CancelCallback = static state => ((AudioSignal)state)._core.TrySetCanceled();

        private UniTaskCompletionSourceCore<bool> _core;
        private CancellationTokenRegistration _registration;

        /// <summary>侵入式链表指针：同一声源的结束等待者，或服务中待分发的结束通知。</summary>
        internal AudioSignal Next;

        internal AudioSignal(CancellationToken cancellationToken)
        {
            if (cancellationToken.CanBeCanceled)
            {
                _registration = cancellationToken.Register(CancelCallback, this);
            }
        }

        internal UniTask<bool> Task => new UniTask<bool>(this, _core.Version);

        internal UniTask VoidTask => new UniTask(this, _core.Version);

        /// <summary>主线程调用；已被取消时不生效。</summary>
        internal void Complete(bool result)
        {
            _registration.Dispose();
            _registration = default;
            _core.TrySetResult(result);
        }

        public bool GetResult(short token) => _core.GetResult(token);

        void IUniTaskSource.GetResult(short token) => _core.GetResult(token);

        public UniTaskStatus GetStatus(short token) => _core.GetStatus(token);

        public UniTaskStatus UnsafeGetStatus() => _core.UnsafeGetStatus();

        public void OnCompleted(Action<object> continuation, object state, short token) => _core.OnCompleted(continuation, state, token);
    }
}
