using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UI;

namespace AlicizaX.UI.Runtime
{
    internal sealed class UISequenceTimeline
    {
        private const float OverlapTolerance = 0.00001f;
        private const int LinearLookupLimit = 8;

        internal readonly struct ParallelTiming
        {
            internal readonly float Start;
            internal readonly float End;
            internal readonly float Duration;
            internal readonly UITransitionEase Ease;
            private readonly float _interval;

            internal ParallelTiming(float start, float end, float duration, UITransitionEase ease)
            {
                Start = start;
                End = end;
                Duration = duration;
                Ease = ease;
                _interval = end - start;
            }

            internal bool Matches(in ParallelTiming other) =>
                Start == other.Start && End == other.End && Duration == other.Duration && Ease == other.Ease;

            internal float Evaluate(float time) => time >= End ? 1f
                : time <= Start ? 0f
                : UIPresetTransition.Evaluate(Ease, (time - Start) / _interval);
        }

        internal readonly struct Issue
        {
            internal readonly int Index;
            internal readonly string Message;

            internal Issue(int index, string message)
            {
                Index = index;
                Message = message;
            }
        }

        internal readonly struct Marker
        {
            internal readonly float Time;
            internal readonly UISequenceCallbackAction Action;
            internal readonly float ParallelProgress;
            internal readonly int Index;

            internal Marker(float time, UISequenceCallbackAction action, int index, float parallelProgress = 0f)
            {
                Time = time;
                Action = action;
                Index = index;
                ParallelProgress = parallelProgress;
            }
        }

        internal readonly struct ChannelKey : IEquatable<ChannelKey>
        {
            private readonly ulong _target;
            private readonly string _property;

            internal ChannelKey(Component target, string property)
            {
                _target = UnityObjectId.Get(target);
                _property = property;
            }

            public bool Equals(ChannelKey other) => _target == other._target && _property == other._property;
            public override bool Equals(object obj) => obj is ChannelKey other && Equals(other);
            public override int GetHashCode() => unchecked((_target.GetHashCode() * 397) ^ _property.GetHashCode());
        }

        internal struct Track
        {
            internal Component Target;
            internal UISequencePropertyAction AppliedAction;
            internal Vector4 Applied;
            internal UISequencePropertyAction ChannelAction;
            internal ChannelKey Key;
            internal Vector4 Original;
            internal Vector4 Initial;
            internal int First;
            internal int Last;
            internal int Cursor;
            internal int RestIndex;
        }

        private struct Segment
        {
            internal UISequencePropertyAction Action;
            internal Vector4 From;
            internal Vector4 To;
            internal Vector4 Delta;
            internal UIAnimationProperty Property;
            internal int TrackIndex;
            internal float Start;
            internal float End;
            internal UITransitionEase Ease;
            internal int Next;
            internal bool HasEarlierFullValue;
            internal bool WritesFullValue;
        }

        private struct Rest
        {
            internal ChannelKey Key;
            internal Component Target;
            internal UISequencePropertyAction Action;
            internal Vector4 Original;
            internal Vector4 Last;
            internal bool RestoreOnOpen;
        }

        internal struct LayoutClip
        {
            internal Component Target;
            internal UISequencePropertyAction Action;
            internal int Index;
            internal ChannelKey Key;
            internal int Channel;
            internal float Start;
            internal float End;
            internal UITransitionEase Ease;
            internal UIAnimationProperty Property;
            internal bool MayOverlap;
        }

        internal sealed class Layout
        {
            private static IComparer<LayoutClip> _clipOrder;
            private static readonly List<Marker> EmptyMarkers = new(0);
            private Dictionary<ChannelKey, (int Index, float End)> _channels;
            private List<Marker> _markers;
            internal LayoutClip[] Clips = Array.Empty<LayoutClip>();
            internal int ClipCount { get; private set; }
            private IReadOnlyList<UISequenceClip> _source;
            private int _sourceCount;
            private int _revision;

            internal int ChannelCount { get; private set; }
            internal List<Marker> Markers => _markers ?? EmptyMarkers;
            internal float MarkerDuration { get; private set; }
            internal bool IsParallel { get; private set; }
            internal ParallelTiming Timing { get; private set; }

            internal bool TryGetChannel(ChannelKey key, out int channel)
            {
                if (ClipCount > LinearLookupLimit)
                {
                    bool found = _channels.TryGetValue(key, out var value);
                    channel = value.Index;
                    return found;
                }

                for (int i = 0; i < ClipCount; i++)
                {
                    ref readonly LayoutClip clip = ref Clips[i];
                    if (!clip.Key.Equals(key)) continue;
                    channel = clip.Channel;
                    return true;
                }

                channel = -1;
                return false;
            }

            internal void Update(IReadOnlyList<UISequenceClip> clips, int revision)
            {
                int count = clips.Count;
                if (ReferenceEquals(clips, _source) && _sourceCount == count && _revision == revision) return;
                Build(clips, count, null);
                _source = clips;
                _sourceCount = count;
                _revision = revision;
            }

            internal void Build(IReadOnlyList<UISequenceClip> clips, List<Issue> issues) => Build(clips, clips.Count, issues);

            private void Build(IReadOnlyList<UISequenceClip> clips, int count, List<Issue> issues)
            {
                int previousCount = ClipCount;
                EnsureCapacity(ref Clips, count);
                _markers?.Clear();
                MarkerDuration = 0f;

                int accepted = CollectClips(clips, count, issues, out bool sorted, out bool sortedMarkers);
                if (!sorted) SortClips(accepted);
                if (!sortedMarkers) SortMarkers();

                ChannelCount = accepted > LinearLookupLimit ? IndexChannels(accepted) : AssignChannels(accepted);
                ClipCount = accepted;
                if (previousCount > accepted) Array.Clear(Clips, accepted, previousCount - accepted);
                IsParallel = accepted > 0 && accepted == ChannelCount && TrySetParallelTiming(accepted);
            }

            private int CollectClips(IReadOnlyList<UISequenceClip> clips, int count, List<Issue> issues,
                out bool sorted, out bool sortedMarkers)
            {
                int accepted = 0;
                float previousStart = 0f;
                sorted = true;
                sortedMarkers = true;
                for (int i = 0; i < count; i++)
                {
                    UISequenceClip clip = clips[i];
                    if (clip == null || !clip.enabled) continue;

                    float start = clip.start;
                    if (!(start >= 0f) || float.IsInfinity(start))
                    {
                        issues?.Add(new Issue(i, "Start must be a finite, non-negative time."));
                        continue;
                    }
                    if (clip.action is UISequenceCallbackAction callback)
                    {
                        sortedMarkers &= AddMarker(start, callback, i);
                        continue;
                    }

                    Component target = clip.target;
                    if (clip.action is not UISequencePropertyAction action || !action.MatchesTarget(target))
                    {
                        issues?.Add(new Issue(i, "Choose an action that applies to the target component."));
                        continue;
                    }

                    float end = start + clip.duration;
                    if (!(end > start) || float.IsInfinity(end))
                    {
                        issues?.Add(new Issue(i, "Duration must be a finite, positive time."));
                        continue;
                    }
                    if ((action.fromMode == UISequenceStartValue.Value && !IsFinite(action.fromValue))
                        || (action.toMode == UISequenceEndValue.Value && !IsFinite(action.toValue)))
                    {
                        issues?.Add(new Issue(i, "Action values must be finite."));
                        continue;
                    }

                    if (start < previousStart) sorted = false;
                    previousStart = start;
                    Clips[accepted++] = new LayoutClip
                    {
                        Index = i,
                        Key = new ChannelKey(target, action.PropertyKey),
                        Target = target,
                        Action = action,
                        Start = start,
                        End = end,
                        Ease = clip.ease,
                        Property = action.AnimationProperty,
                    };
                }

                return accepted;
            }

            private bool AddMarker(float time, UISequenceCallbackAction action, int index)
            {
                (_markers ??= new List<Marker>()).Add(new Marker(time, action, index));
                if (time < MarkerDuration) return false;
                MarkerDuration = time;
                return true;
            }

            private void SortClips(int count)
            {
                _clipOrder ??= Comparer<LayoutClip>.Create(static (a, b) => CompareTimeAndIndex(a.Start, b.Start, a.Index, b.Index));
                Array.Sort(Clips, 0, count, _clipOrder);
            }

            private void SortMarkers() => _markers.Sort(static (a, b) => CompareTimeAndIndex(a.Time, b.Time, a.Index, b.Index));

            private int AssignChannels(int count)
            {
                int nextChannel = 0;
                LayoutClip[] clips = Clips;
                for (int i = 0; i < count; i++)
                {
                    ref LayoutClip entry = ref clips[i];
                    int channel = -1;
                    for (int j = 0; j < i; j++)
                    {
                        ref readonly LayoutClip previous = ref clips[j];
                        if (!previous.Key.Equals(entry.Key)) continue;
                        channel = previous.Channel;
                        entry.MayOverlap |= entry.Start < previous.End - OverlapTolerance;
                    }
                    entry.Channel = channel >= 0 ? channel : nextChannel++;
                }
                return nextChannel;
            }

            private int IndexChannels(int count)
            {
                var channels = _channels ??= new Dictionary<ChannelKey, (int Index, float End)>();
                channels.Clear();
                int nextChannel = 0;
                for (int i = 0; i < count; i++)
                {
                    ref LayoutClip entry = ref Clips[i];
                    if (channels.TryGetValue(entry.Key, out var channel))
                    {
                        entry.Channel = channel.Index;
                        entry.MayOverlap = entry.Start < channel.End - OverlapTolerance;
                        channels[entry.Key] = (channel.Index, Mathf.Max(entry.End, channel.End));
                    }
                    else
                    {
                        entry.Channel = nextChannel++;
                        channels.Add(entry.Key, (entry.Channel, entry.End));
                    }
                }
                return nextChannel;
            }

            private bool TrySetParallelTiming(int count)
            {
                ref readonly LayoutClip first = ref Clips[0];
                for (int i = 1; i < count; i++)
                {
                    ref readonly LayoutClip clip = ref Clips[i];
                    if (clip.Start != first.Start || clip.End != first.End || clip.Ease != first.Ease) return false;
                }

                Timing = new ParallelTiming(first.Start, first.End, Mathf.Max(first.End, MarkerDuration), first.Ease);
                if (_markers is { Count: > 0 }) ResolveMarkerProgress();
                return true;
            }

            private void ResolveMarkerProgress()
            {
                for (int i = 0; i < _markers.Count; i++)
                {
                    Marker marker = _markers[i];
                    _markers[i] = new Marker(marker.Time, marker.Action, marker.Index, Timing.Evaluate(marker.Time));
                }
            }

            private static int CompareTimeAndIndex(float aTime, float bTime, int aIndex, int bIndex)
            {
                int order = aTime.CompareTo(bTime);
                return order != 0 ? order : aIndex.CompareTo(bIndex);
            }
        }

        private int[] _active = Array.Empty<int>();
        private int _activeCount;
        private Rest[] _rest = Array.Empty<Rest>();
        private Dictionary<ChannelKey, int> _restIndices;
        private int _restCount;
        private Track[] _tracks = Array.Empty<Track>();
        private Segment[] _segments = Array.Empty<Segment>();
        private int[] _trackByChannel = Array.Empty<int>();
        private int _trackCount;
        private int _segmentCount;
        private Layout _layout;
        private Layout _previewLayout;
        private float _sampleTime;
        private int _authoredSegmentCount;
        private int _nextStart;
        private bool _initialPoseMatches;

        internal float Duration { get; private set; }
        private int _revision;

        internal int Revision => _revision;
        internal ArraySegment<Track> Tracks => new(_tracks, 0, _trackCount);
        internal List<Marker> Markers => _layout.Markers;

        internal int Prepare(IReadOnlyList<UISequenceClip> clips, bool opening = false, bool interrupted = false,
            List<Issue> issues = null)
        {
            _previewLayout ??= new Layout();
            _previewLayout.Build(clips, issues);
            return Prepare(_previewLayout, opening, interrupted, issues);
        }

        internal int Prepare(Layout layout, bool opening, bool interrupted, List<Issue> issues = null)
        {
            int revision = ++_revision;
            _layout = layout;
            int oldTrackCount = _trackCount;
            int oldSegmentCount = _segmentCount;
            _trackCount = 0;
            _segmentCount = 0;
            _activeCount = 0;
            _nextStart = 0;
            bool distinctTracks = layout.IsParallel;
            if (!distinctTracks) ResetChannelTracks(layout.ChannelCount);
            EnsureCapacity(ref _tracks, layout.ChannelCount);
            EnsureCapacity(ref _segments, layout.ClipCount);
            Duration = layout.MarkerDuration;
            _sampleTime = -1f;
            _initialPoseMatches = distinctTracks;
            int matchedRest = 0;
            LayoutClip[] clips = layout.Clips;

            for (int i = 0; i < layout.ClipCount; i++)
            {
                ref readonly LayoutClip entry = ref clips[i];
                UISequencePropertyAction action = entry.Action;
                if (!action.CanPlay(entry.Target))
                {
                    issues?.Add(new Issue(entry.Index, "Choose an action that applies to the target component."));
                    continue;
                }

                bool direct = entry.Property != UIAnimationProperty.Custom;
                int trackIndex = distinctTracks ? -1 : _trackByChannel[entry.Channel];
                bool hasTrack = trackIndex >= 0;
                if (hasTrack)
                {
                    if (entry.MayOverlap && entry.Start < _segments[_tracks[trackIndex].Last].End - OverlapTolerance)
                    {
                        issues?.Add(new Issue(entry.Index, "This clip overlaps another clip on the same property."));
                        continue;
                    }
                }
                else
                {
                    trackIndex = _trackCount++;
                }

                ref Track track = ref _tracks[trackIndex];
                if (!hasTrack)
                {
                    Vector4 current = action.Read(entry.Target);
                    Vector4 original = current;
                    int restIndex = _restCount == 0 ? -1 : FindRest(entry.Key);
                    if (restIndex >= 0)
                    {
                        original = RestoreOriginal(in _rest[restIndex], current, interrupted);
                        matchedRest++;
                    }
                    InitTrack(ref track, entry.Key, entry.Target, action, original, current, restIndex);
                    if (!distinctTracks) _trackByChannel[entry.Channel] = trackIndex;
                }

                Vector4 previous = hasTrack ? _segments[track.Last].To : track.Original;
                Vector4 from;
                if (interrupted && !hasTrack)
                {
                    from = track.Initial;
                }
                else
                {
                    from = action.fromMode switch
                    {
                        UISequenceStartValue.Previous => previous,
                        UISequenceStartValue.Value => action.ResolveValue(track.Original, previous, action.fromValue),
                        _ => direct ? track.Original : action.ResolveOriginal(track.Original, previous),
                    };
                }

                Vector4 to = action.toMode == UISequenceEndValue.Value
                    ? action.ResolveValue(track.Original, from, action.toValue)
                    : direct ? track.Original : action.ResolveOriginal(track.Original, from);
                _initialPoseMatches = _initialPoseMatches && direct && track.Initial.Equals(from);
                ref Segment segment = ref _segments[_segmentCount];
                segment.Action = action;
                segment.TrackIndex = trackIndex;
                segment.From = from;
                segment.To = to;
                segment.Delta = direct ? to - from : default;
                segment.Start = entry.Start;
                segment.End = entry.End;
                segment.Ease = entry.Ease;
                segment.Property = entry.Property;
                segment.Next = -1;
                segment.HasEarlierFullValue = false;
                Append(ref track, ref segment, direct || action.WritesFullValue);
                if (entry.End > Duration) Duration = entry.End;
            }

            _authoredSegmentCount = _segmentCount;
            if (opening && matchedRest < _restCount) AddCloseOnlyTracks(interrupted);
            if (oldTrackCount > _trackCount) Array.Clear(_tracks, _trackCount, oldTrackCount - _trackCount);
            if (oldSegmentCount > _segmentCount) Array.Clear(_segments, _segmentCount, oldSegmentCount - _segmentCount);
            return revision;
        }

        private void ResetChannelTracks(int count)
        {
            EnsureCapacity(ref _trackByChannel, count);
            Array.Fill(_trackByChannel, -1, 0, count);
        }

        private static void EnsureCapacity<T>(ref T[] buffer, int capacity)
        {
            if (buffer.Length >= capacity) return;
            if (buffer.Length == 0) buffer = new T[capacity];
            else Array.Resize(ref buffer, Math.Max(capacity, buffer.Length * 2));
        }

        private int FindRest(ChannelKey key)
        {
            if (_restIndices != null) return _restIndices.TryGetValue(key, out int index) ? index : -1;
            Rest[] rest = _rest;
            for (int i = 0; i < _restCount; i++)
            {
                if (rest[i].Key.Equals(key)) return i;
            }
            return -1;
        }

        private int AddRest(ChannelKey key)
        {
            int index = _restCount++;
            if (index == _rest.Length)
            {
                if (index == 0) _rest = new Rest[Math.Max(1, _trackCount)];
                else Array.Resize(ref _rest, index * 2);
            }
            _rest[index].Key = key;
            if (index >= LinearLookupLimit) IndexRest(key, index);
            return index;
        }

        private void IndexRest(ChannelKey key, int index)
        {
            if (_restIndices != null)
            {
                _restIndices.Add(key, index);
                return;
            }

            _restIndices = new Dictionary<ChannelKey, int>(_restCount);
            for (int i = 0; i < _restCount; i++) _restIndices.Add(_rest[i].Key, i);
        }

        private static Vector4 RestoreOriginal(in Rest rest, Vector4 current, bool interrupted)
        {
            if (rest.Action.WritesFullValue) return interrupted || rest.Last == current ? rest.Original : current;
            return interrupted || rest.Action.MergeWrittenValue(rest.Last, current) == current
                ? rest.Action.MergeWrittenValue(rest.Original, current)
                : current;
        }

        private static bool IsFinite(Vector4 value) =>
            float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z) && float.IsFinite(value.w);

        private static void InitTrack(ref Track track, ChannelKey key, Component target, UISequencePropertyAction action,
            Vector4 original, Vector4 current, int restIndex)
        {
            track.Key = key;
            track.Target = target;
            track.ChannelAction = action;
            track.AppliedAction = null;
            track.Applied = default;
            track.Original = original;
            track.Initial = current;
            track.First = -1;
            track.Last = -1;
            track.Cursor = -1;
            track.RestIndex = restIndex;
        }

        private void Append(ref Track track, ref Segment segment, bool writesFullValue)
        {
            segment.WritesFullValue = writesFullValue;
            int next = _segmentCount++;
            if (track.Last >= 0)
            {
                segment.HasEarlierFullValue = track.ChannelAction.WritesFullValue;
                _segments[track.Last].Next = next;
                if (!segment.HasEarlierFullValue && writesFullValue) track.ChannelAction = segment.Action;
            }
            else
            {
                track.First = next;
                track.Cursor = next;
            }

            track.Last = next;
        }

        private void AddCloseOnlyTracks(bool interrupted)
        {
            for (int i = 0; i < _restCount; i++)
            {
                ref readonly Rest rest = ref _rest[i];
                if (!rest.RestoreOnOpen || rest.Target == null || HasAuthoredTrack(rest.Key)) continue;
                Vector4 current = rest.Action.Read(rest.Target);
                Vector4 original = RestoreOriginal(in rest, current, interrupted);
                int index = _trackCount++;
                EnsureCapacity(ref _tracks, _trackCount);
                EnsureCapacity(ref _segments, _segmentCount + 1);
                ref Track track = ref _tracks[index];
                InitTrack(ref track, rest.Key, rest.Target, rest.Action, original, current, i);
                track.Applied = current;
                track.AppliedAction = rest.Action;
                ref Segment segment = ref _segments[_segmentCount];
                segment = new Segment
                {
                    Action = rest.Action,
                    TrackIndex = index,
                    From = current,
                    To = original,
                    End = interrupted ? Duration : 0f,
                    Next = -1,
                };
                Append(ref track, ref segment, rest.Action.WritesFullValue);
            }
        }

        private bool HasAuthoredTrack(ChannelKey key)
        {
            if (!_layout.TryGetChannel(key, out int channel)) return false;
            if (!_layout.IsParallel) return _trackByChannel[channel] >= 0;
            if (_authoredSegmentCount == _layout.ClipCount) return true;
            for (int i = 0; i < _authoredSegmentCount; i++)
            {
                if (_tracks[i].Key.Equals(key)) return true;
            }
            return false;
        }

        internal bool TryGetParallelTiming(out ParallelTiming timing)
        {
            timing = _layout.Timing;
            return _layout.IsParallel && _segmentCount == _layout.ClipCount && _authoredSegmentCount == _segmentCount;
        }

        internal bool StartParallel()
        {
            if (!_initialPoseMatches) return SampleParallel(0f, 0f, atStart: true, atEnd: false);
            _sampleTime = 0f;
            for (int i = 0; i < _trackCount; i++)
            {
                ref Track track = ref _tracks[i];
                track.Applied = track.Initial;
                track.AppliedAction = track.ChannelAction;
            }
            return true;
        }

        /// <summary>并行时间线：每条轨道恰好一个片段（下标相同），共享同一进度。</summary>
        internal bool SampleParallel(float time, float progress, bool atStart, bool atEnd)
        {
            if (time == _sampleTime) return true;
            int version = _revision;
            Track[] tracks = _tracks;
            Segment[] segments = _segments;
            int count = _trackCount;
            _sampleTime = time;
            for (int i = 0; i < count; i++)
            {
                ref readonly Segment segment = ref segments[i];
                bool wrote;
                if (segment.Property != UIAnimationProperty.Custom)
                {
                    Vector4 value;
                    if (atEnd)
                    {
                        value = segment.To;
                    }
                    else if (atStart)
                    {
                        value = segment.From;
                    }
                    else
                    {
                        value.x = segment.From.x + segment.Delta.x * progress;
                        value.y = segment.From.y + segment.Delta.y * progress;
                        value.z = segment.From.z + segment.Delta.z * progress;
                        value.w = segment.From.w + segment.Delta.w * progress;
                    }
                    wrote = WriteDirect(ref tracks[i], segment.Property, segment.Action, in value);
                }
                else
                {
                    wrote = WriteParallelAction(ref tracks[i], in segment, progress, atStart, atEnd);
                }
                if (wrote && version != _revision) return false;
            }
            return true;
        }

        /// <summary>
        /// 直写快路径，与对应动作的 Write 等价：值未变或目标已销毁时不写。
        /// AppliedAction 只在变化时才写：增量 GC 下每次引用字段赋值都要走写屏障。
        /// </summary>
        private static bool WriteDirect(ref Track track, UIAnimationProperty property, UISequencePropertyAction action,
            in Vector4 value)
        {
            UISequencePropertyAction applied = track.AppliedAction;
            if (applied != null && track.Applied.x == value.x && track.Applied.y == value.y
                && track.Applied.z == value.z && track.Applied.w == value.w) return false;
            Component target = track.Target;
            if (target == null) return false;
            track.Applied = value;
            if (!ReferenceEquals(applied, action)) track.AppliedAction = action;
            switch (property)
            {
                case UIAnimationProperty.LocalScale:
                    Unsafe.As<Transform>(target).localScale = new Vector3(value.x, value.y, value.z);
                    break;
                case UIAnimationProperty.CanvasGroupAlpha:
                    Unsafe.As<CanvasGroup>(target).alpha = Mathf.Clamp01(value.x);
                    break;
                case UIAnimationProperty.AnchoredPosition:
                    Unsafe.As<RectTransform>(target).anchoredPosition = new Vector2(value.x, value.y);
                    break;
                case UIAnimationProperty.SizeDelta:
                    Unsafe.As<RectTransform>(target).sizeDelta = new Vector2(value.x, value.y);
                    break;
                case UIAnimationProperty.LocalPosition:
                    Unsafe.As<Transform>(target).localPosition = new Vector3(value.x, value.y, value.z);
                    break;
                case UIAnimationProperty.GraphicColor:
                    Unsafe.As<Graphic>(target).color = new Color(value.x, value.y, value.z, Mathf.Clamp01(value.w));
                    break;
                case UIAnimationProperty.ImageFillAmount:
                    Unsafe.As<Image>(target).fillAmount = value.x;
                    break;
                default:
                    action.Write(target, value);
                    break;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool WriteParallelAction(ref Track track, in Segment segment, float progress, bool atStart, bool atEnd)
        {
            UISequencePropertyAction action = segment.Action;
            Vector4 value = atEnd ? segment.To : atStart ? segment.From : action.Interpolate(segment.From, segment.To, progress);
            if (track.AppliedAction != null && track.Applied.Equals(value)) return false;
            Component target = track.Target;
            if (target == null) return false;
            track.Applied = value;
            track.AppliedAction ??= action;
            action.Write(target, value);
            return true;
        }

        internal bool Sample(float time)
        {
            if (time == _sampleTime) return true;
            int revision = _revision;
            bool rewind = time < _sampleTime;
            bool reset = _sampleTime < 0f || rewind;
            _sampleTime = time;
            if (reset)
            {
                EnsureCapacity(ref _active, _trackCount);
                _activeCount = 0;
                _nextStart = 0;
                while (_nextStart < _authoredSegmentCount && _segments[_nextStart].Start <= time) _nextStart++;
                for (int i = 0; i < _trackCount; i++)
                {
                    if (!SampleTrack(i, time, rewind, revision, out bool active)) return false;
                    if (active) _active[_activeCount++] = i;
                }
                return true;
            }

            while (_nextStart < _authoredSegmentCount && _segments[_nextStart].Start <= time)
                Activate(_segments[_nextStart++].TrackIndex);

            int[] tracks = _active;
            int count = _activeCount;
            int remaining = 0;
            for (int i = 0; i < count; i++)
            {
                int trackIndex = tracks[i];
                if (!SampleTrack(trackIndex, time, false, revision, out bool active)) return false;
                if (!active) continue;
                if (remaining != i) tracks[remaining] = trackIndex;
                remaining++;
            }
            _activeCount = remaining;
            return true;
        }

        /// <summary>按轨道下标有序插入活动表（表很短，线性挪位即可）。</summary>
        private void Activate(int trackIndex)
        {
            int[] active = _active;
            int position = _activeCount;
            while (position > 0 && active[position - 1] > trackIndex) position--;
            if (position > 0 && active[position - 1] == trackIndex) return;
            for (int i = _activeCount; i > position; i--) active[i] = active[i - 1];
            active[position] = trackIndex;
            _activeCount++;
        }

        private int FindSegment(int cursor, float time)
        {
            Segment[] segments = _segments;
            int next = segments[cursor].Next;
            while (next >= 0 && segments[next].Start <= time)
            {
                cursor = next;
                next = segments[cursor].Next;
            }
            return cursor;
        }

        private static Vector4 ValueAt(in Segment segment, float time) =>
            time >= segment.End ? segment.To
                : time <= segment.Start ? segment.From
                : segment.Action.Interpolate(segment.From, segment.To,
                    UIPresetTransition.Evaluate(segment.Ease, (time - segment.Start) / (segment.End - segment.Start)));

        private bool SampleTrack(int index, float time, bool rewind, int revision, out bool active)
        {
            ref Track track = ref _tracks[index];
            int cursor = FindSegment(rewind ? track.First : track.Cursor, time);
            track.Cursor = cursor;
            ref readonly Segment segment = ref _segments[cursor];
            active = time >= segment.Start && time < segment.End;
            if (segment.Property != UIAnimationProperty.Custom)
            {
                Vector4 value;
                if (time >= segment.End)
                {
                    value = segment.To;
                }
                else if (time <= segment.Start)
                {
                    value = segment.From;
                }
                else
                {
                    float progress = UIPresetTransition.Evaluate(segment.Ease,
                        (time - segment.Start) / (segment.End - segment.Start));
                    value.x = segment.From.x + segment.Delta.x * progress;
                    value.y = segment.From.y + segment.Delta.y * progress;
                    value.z = segment.From.z + segment.Delta.z * progress;
                    value.w = segment.From.w + segment.Delta.w * progress;
                }
                return !WriteDirect(ref track, segment.Property, segment.Action, in value) || revision == _revision;
            }

            return SampleCustom(ref track, in segment, time, revision);
        }

        private bool SampleCustom(ref Track track, in Segment segment, float time, int revision)
        {
            Vector4 value = ValueAt(in segment, time);
            UISequencePropertyAction writer = segment.Action;
            Vector4 last = track.AppliedAction != null ? track.Applied : track.Initial;
            bool writesFullValue = segment.WritesFullValue;
            if (!writesFullValue)
            {
                if ((segment.HasEarlierFullValue || track.AppliedAction?.WritesFullValue == true)
                    && !writer.MergeWrittenValue(last, value).Equals(last))
                {
                    writer = track.ChannelAction;
                    writesFullValue = true;
                }
                else
                {
                    value = writer.MergeWrittenValue(value, last);
                }
            }

            if ((track.AppliedAction == null || !last.Equals(value)) && track.Target != null)
            {
                track.Applied = value;
                if (writesFullValue || track.AppliedAction == null) track.AppliedAction = writer;
                writer.Write(track.Target, value);
                return revision == _revision;
            }
            return true;
        }

        internal void Remember(bool opening)
        {
            for (int i = 0; i < _trackCount; i++)
            {
                ref Track track = ref _tracks[i];
                if (track.AppliedAction == null) continue;
                if (track.RestIndex < 0) track.RestIndex = AddRest(track.Key);
                ref Rest rest = ref _rest[track.RestIndex];
                rest.Target = track.Target;
                rest.Action = track.AppliedAction;
                rest.Original = track.Original;
                rest.Last = track.Applied;
                rest.RestoreOnOpen = !opening;
            }
        }
    }
}
