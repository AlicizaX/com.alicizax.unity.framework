using System;
using System.Diagnostics;
using System.Threading;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 延迟释放队列：Detach 时音频线程仍在读取，环形缓冲要等这次读取结束后再释放。
    /// 主线程每帧检查一次；只有停止恰好碰上读取时才会有条目。
    /// </summary>
    internal sealed unsafe class AudioStreamReleaseQueue
    {
        private struct Pending
        {
            public AudioStreamPort Port;
            public IntPtr Token;
            public AudioRingHeader* Ring;
            public int Seq;
        }

        private Pending[] _items;
        private int _count;

        internal AudioStreamReleaseQueue(int capacity)
        {
            _items = new Pending[capacity < 4 ? 4 : capacity];
        }

        internal int Count => _count;

        internal void Add(AudioStreamPort port, IntPtr token, AudioRingHeader* ring, int seq)
        {
            if (_count == _items.Length)
            {
                Array.Resize(ref _items, _items.Length << 1);
            }

            _items[_count++] = new Pending { Port = port, Token = token, Ring = ring, Seq = seq };
        }

        internal void Poll()
        {
            for (int i = _count - 1; i >= 0; i--)
            {
                ref Pending item = ref _items[i];
                if (!item.Port.HasReadEnded(item.Token, item.Seq))
                {
                    continue;
                }

                AudioRing.ReleaseConsumerAndRef(item.Ring);
                AudioStreamPort.ReleaseDetachToken(item.Token);
                _items[i] = _items[--_count];
                _items[_count] = default;
            }
        }

        /// <summary>
        /// 服务释放时调用：一次读取最多持续一个 DSP 缓冲，短暂等待后释放；
        /// 超时放弃未完成的环形缓冲以避免 UAF，同时仍释放独立的交接槽令牌引用，防止原生槽位泄漏。
        /// </summary>
        internal void Drain(int timeoutMilliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            var spin = new SpinWait();
            while (_count > 0)
            {
                Poll();
                if (_count == 0 || stopwatch.ElapsedMilliseconds > timeoutMilliseconds)
                {
                    break;
                }

                spin.SpinOnce();
            }

            for (int i = 0; i < _count; i++)
            {
                AudioStreamPort.ReleaseDetachToken(_items[i].Token);
                _items[i] = default;
            }

            _count = 0;
        }
    }
}
