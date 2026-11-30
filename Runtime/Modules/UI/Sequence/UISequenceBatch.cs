using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    internal static class UISequenceBatch
    {
        private static readonly List<Group> Pending = new();
        private static readonly List<Group> Active = new();
        private static readonly Action TickAction = Tick;
        private static bool _scheduled;

        internal static UniTask Enqueue(UISequencePlayer player, int revision, in UISequenceTimeline.ParallelTiming timing,
            IUIBatchedAnimationAdapter adapter, bool unscaled)
        {
            double started = unscaled ? Time.unscaledTimeAsDouble : Time.timeAsDouble;
            Group group = null;
            for (int i = 0; i < Pending.Count; i++)
            {
                Group candidate = Pending[i];
                if (!candidate.Matches(in timing, adapter, started, unscaled)) continue;
                group = candidate;
                break;
            }

            if (group == null)
            {
                IUIAnimationBatchClock clock = adapter?.CreateBatchClock(timing.Duration, unscaled);
                group = MemoryPool.Acquire<Group>();
                group.Initialize(in timing, adapter, clock, started, unscaled);
                Pending.Add(group);
            }

            var source = AutoResetUniTaskCompletionSource.Create();
            group.Add(new Entry(player, revision, source));
            if (!_scheduled)
            {
                _scheduled = true;
                PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
            }
            return source.Task;
        }

        private static void Tick()
        {
            if (Pending.Count > 0)
            {
                Active.AddRange(Pending);
                Pending.Clear();
            }

            double scaled = Time.timeAsDouble;
            double unscaled = Time.unscaledTimeAsDouble;
            int remaining = 0;
            for (int i = 0; i < Active.Count; i++)
            {
                Group group = Active[i];
                if (group.Advance(scaled, unscaled))
                {
                    if (remaining != i) Active[remaining] = group;
                    remaining++;
                }
                else
                {
                    MemoryPool.Release(group);
                }
            }

            if (remaining < Active.Count) Active.RemoveRange(remaining, Active.Count - remaining);
            _scheduled = remaining > 0 || Pending.Count > 0;
            if (_scheduled) PlayerLoopHelper.AddContinuation(PlayerLoopTiming.LastPreLateUpdate, TickAction);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            for (int i = 0; i < Active.Count; i++) MemoryPool.Release(Active[i]);
            for (int i = 0; i < Pending.Count; i++) MemoryPool.Release(Pending[i]);
            Active.Clear();
            Pending.Clear();
            _scheduled = false;
        }

        private readonly struct Entry
        {
            internal readonly UISequencePlayer Player;
            internal readonly int Revision;
            internal readonly AutoResetUniTaskCompletionSource Completion;

            internal Entry(UISequencePlayer player, int revision, AutoResetUniTaskCompletionSource completion)
            {
                Player = player;
                Revision = revision;
                Completion = completion;
            }
        }

        private sealed class Group : MemoryObject
        {
            private Entry[] _entries = Array.Empty<Entry>();
            private int _entryCount;
            private UISequenceTimeline.ParallelTiming _timing;
            private IUIBatchedAnimationAdapter _adapter;
            private IUIAnimationBatchClock _clock;
            private double _started;
            private bool _unscaled;

            public Group() { }

            internal bool Matches(in UISequenceTimeline.ParallelTiming timing, IUIBatchedAnimationAdapter adapter,
                double started, bool unscaled) =>
                ReferenceEquals(adapter, _adapter) && started == _started && unscaled == _unscaled && _timing.Matches(in timing);

            internal void Initialize(in UISequenceTimeline.ParallelTiming timing, IUIBatchedAnimationAdapter adapter,
                IUIAnimationBatchClock clock, double started, bool unscaled)
            {
                _timing = timing;
                _adapter = adapter;
                _started = started;
                _unscaled = unscaled;
                _clock = clock;
            }

            internal void Add(Entry entry)
            {
                if (_entryCount == _entries.Length) Array.Resize(ref _entries, Math.Max(4, _entryCount * 2));
                _entries[_entryCount++] = entry;
            }

            internal bool Advance(double scaled, double unscaled)
            {
                float time = (float)((_unscaled ? unscaled : scaled) - _started);
                bool running = _clock == null || _clock.TryGetTime(out time);
                time = Mathf.Min(time, _timing.Duration);
                float progress = _timing.Evaluate(time);
                bool atStart = time <= _timing.Start;
                bool atEnd = time >= _timing.End;
                Entry[] entries = _entries;
                int count = _entryCount;
                int remaining = 0;
                for (int i = 0; i < count; i++)
                {
                    ref readonly Entry entry = ref entries[i];
                    Exception error = null;
                    try
                    {
                        if (running && entry.Player.AdvanceBatch(entry.Revision, in _timing, time, progress, atStart, atEnd))
                        {
                            if (remaining != i) entries[remaining] = entry;
                            remaining++;
                            continue;
                        }
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }

                    entry.Player.FinishBatch(entry.Revision);
                    if (error == null) entry.Completion.TrySetResult();
                    else entry.Completion.TrySetException(error);
                }

                if (remaining < count) Array.Clear(entries, remaining, count - remaining);
                _entryCount = remaining;
                return remaining > 0;
            }

            public override void Clear()
            {
                _clock?.Dispose();
                _clock = null;
                _adapter = null;
                if (_entryCount > 0) Array.Clear(_entries, 0, _entryCount);
                _entryCount = 0;
            }
        }
    }
}
