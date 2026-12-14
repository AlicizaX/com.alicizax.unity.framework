using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    internal sealed class UISequencePlayer : IUITransitionPlayback
    {
        private readonly UISequenceTransition _owner;
        private readonly UISequenceTimeline _timeline = new();
        private UISequenceTimeline.Layout _openLayout;
        private UISequenceTimeline.Layout _closeLayout;
        private UISequenceTimeline.ParallelTiming _timing;
        private double _started;
        private float _duration;
        private float _nextMarkerTime;
        private int _nextMarker;
        private bool _parallel;
        private bool _playing;
        private bool _opening;
        private bool _unscaled;

        internal UISequencePlayer(UISequenceTransition owner) => _owner = owner;

        /// <param name="reversed">关闭时倒放打开时间线：clips 传打开片段，与打开共用同一份 layout。</param>
        internal UniTask Play(IReadOnlyList<UISequenceClip> clips, int clipRevision, bool opening, bool reversed, bool snap,
            bool unscaled)
        {
            bool interrupted = _playing;
            if (interrupted) Finish();
            UISequenceTimeline.Layout layout = opening || reversed
                ? (_openLayout ??= new UISequenceTimeline.Layout())
                : (_closeLayout ??= new UISequenceTimeline.Layout());
            layout.Update(clips, clipRevision);
            int version = _timeline.Prepare(layout, opening, interrupted, reversed: reversed);
            List<UISequenceTimeline.Marker> markers = _timeline.Markers;
            _opening = opening;
            _nextMarker = 0;
            _nextMarkerTime = markers.Count > 0 ? markers[0].Time : float.PositiveInfinity;
            _duration = _timeline.Duration;
            _playing = true;
            try
            {
                if (snap)
                {
                    Snap(version);
                    return UniTask.CompletedTask;
                }

                _parallel = _timeline.TryGetParallelTiming(out _timing);
                if (!(_parallel ? _timeline.StartParallel(_timing.Evaluate(0f)) : _timeline.Sample(0f)))
                    return UniTask.CompletedTask;
                if (_duration <= 0f && markers.Count == 0)
                {
                    Complete(version);
                    return UniTask.CompletedTask;
                }

                _unscaled = unscaled;
                _started = unscaled ? Time.unscaledTimeAsDouble : Time.timeAsDouble;
                return UITransitionRunner.Enqueue(this, version);
            }
            catch (Exception error)
            {
                Complete(version);
                return UniTask.FromException(error);
            }
        }

        public bool Advance(int version, double scaledNow, double unscaledNow)
        {
            if (!IsCurrent(version)) return false;
            float time = (float)((_unscaled ? unscaledNow : scaledNow) - _started);
            float duration = _duration;
            if (time > duration) time = duration;
            if (_nextMarkerTime <= time && !InvokeMarkers(version, time, false)) return false;
            if (_parallel)
            {
                if (!_timeline.SampleParallel(time, _timing.Evaluate(time))) return false;
            }
            else if (!_timeline.Sample(time))
            {
                return false;
            }
            return time < duration;
        }

        public void Complete(int version)
        {
            if (_playing && version == _timeline.Revision) Finish();
        }

        private bool IsCurrent(int version) => version == _timeline.Revision && _owner != null;

        private void Snap(int version)
        {
            if (!_timeline.Sample(_duration)) return;
            Finish();
            InvokeMarkers(version, _duration, true);
        }

        private bool InvokeMarkers(int version, float time, bool snap)
        {
            List<UISequenceTimeline.Marker> markers = _timeline.Markers;
            while (_nextMarker < markers.Count)
            {
                UISequenceTimeline.Marker marker = markers[_nextMarker];
                if (marker.Time > time) break;
                _nextMarker++;
                _nextMarkerTime = _nextMarker < markers.Count ? markers[_nextMarker].Time : float.PositiveInfinity;
                if (snap)
                {
                    if (!marker.Action.invokeOnSnap) continue;
                }
                else if (!SampleMarker(in marker))
                {
                    return false;
                }

                marker.Action.callback.Invoke();
                if (!IsCurrent(version)) return false;
            }
            return true;
        }

        private bool SampleMarker(in UISequenceTimeline.Marker marker) => _parallel
            ? _timeline.SampleParallel(marker.Time, marker.ParallelProgress)
            : _timeline.Sample(marker.Time);

        private void Finish()
        {
            _timeline.Remember(_opening);
            _playing = false;
        }
    }
}
