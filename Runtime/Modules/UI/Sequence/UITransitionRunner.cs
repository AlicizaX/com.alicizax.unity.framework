using System;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    /// <summary>由 <see cref="UITransitionRunner"/> 逐帧推进的一次播放。</summary>
    internal interface IUITransitionPlayback
    {
        /// <summary>推进到当前时刻；返回 false 表示这次播放已结束、已被取代或宿主已销毁。</summary>
        bool Advance(int revision, double scaledTime, double unscaledTime);

        /// <summary>播放结束（含异常）后、任务完成前调用一次。</summary>
        void Complete(int revision);
    }

    /// <summary>
    /// 所有转场共用的逐帧驱动：一个 LastPreLateUpdate 回调遍历一张扁平表，每帧只读一次时钟。
    /// 推进途中新开始的播放从下一帧开始推进；被打断的旧播放在下一次推进时完成它的任务。
    /// </summary>
    internal static class UITransitionRunner
    {
        private struct Entry
        {
            internal IUITransitionPlayback Playback;
            internal int Revision;
            internal AutoResetUniTaskCompletionSource Completion;
        }

        private static readonly Action TickAction = Tick;
        private static Entry[] _entries = new Entry[16];
        private static int _count;
        private static bool _scheduled;

        internal static UniTask Enqueue(IUITransitionPlayback playback, int revision)
        {
            var source = AutoResetUniTaskCompletionSource.Create();
            if (_count == _entries.Length) Array.Resize(ref _entries, _count * 2);
            ref Entry entry = ref _entries[_count++];
            entry.Playback = playback;
            entry.Revision = revision;
            entry.Completion = source;
            if (!_scheduled)
            {
                _scheduled = true;
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
            }
            return source.Task;
        }

        private static void Tick()
        {
            double scaled = Time.timeAsDouble;
            double unscaled = Time.unscaledTimeAsDouble;
            int count = _count;
            int remaining = 0;
            Entry[] entries = _entries;
            for (int i = 0; i < count; i++)
            {
                Entry entry = entries[i];
                Exception error = null;
                bool running;
                try
                {
                    running = entry.Playback.Advance(entry.Revision, scaled, unscaled);
                }
                catch (Exception exception)
                {
                    running = false;
                    error = exception;
                }

                // 回调里开始的新播放可能扩容了表
                entries = _entries;
                if (running)
                {
                    if (remaining != i) entries[remaining] = entry;
                    remaining++;
                    continue;
                }

                entry.Playback.Complete(entry.Revision);
                if (error == null) entry.Completion.TrySetResult();
                else entry.Completion.TrySetException(error);
                entries = _entries;
            }

            int added = _count - count;
            if (added > 0 && remaining != count) Array.Copy(entries, count, entries, remaining, added);
            int total = remaining + added;
            if (total < _count) Array.Clear(entries, total, _count - total);
            _count = total;
            _scheduled = total > 0;
            if (_scheduled) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Array.Clear(_entries, 0, _count);
            _count = 0;
            _scheduled = false;
        }
    }
}
