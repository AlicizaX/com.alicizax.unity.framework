using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    internal sealed class UISequencePlayer
    {
        private readonly UISequenceTransition _owner;
        private readonly UISequenceTimeline _timeline = new();
        private UISequenceTimeline.Layout _openLayout;
        private UISequenceTimeline.Layout _closeLayout;
        private IUIAnimationAdapter _pendingAdapter;
        private IUIAnimationPlayback _playback;
        private double _started;
        private float _adapterTime;
        private float _nextMarkerTime;
        private int _nextMarker;
        private bool _playing;
        private bool _opening;
        private bool _automatic;
        private bool _unscaled;

        internal UISequencePlayer(UISequenceTransition owner) => _owner = owner;

        internal UniTask Play(IReadOnlyList<UISequenceClip> clips, int clipRevision, bool opening, bool snap, bool unscaled)
        {
            bool interrupted = _playing;
            if (interrupted) Finish();
            UISequenceTimeline.Layout layout = opening
                ? (_openLayout ??= new UISequenceTimeline.Layout())
                : (_closeLayout ??= new UISequenceTimeline.Layout());
            layout.Update(clips, clipRevision);
            int version = _timeline.Prepare(layout, opening, interrupted);
            _opening = opening;
            _nextMarker = 0;
            List<UISequenceTimeline.Marker> markers = _timeline.Markers;
            _nextMarkerTime = markers.Count > 0 ? markers[0].Time : float.PositiveInfinity;
            _playing = true;
            IUIAnimationAdapter adapter = snap || _timeline.Duration <= 0f || _timeline.AnimationClipCount == 0 ? null : GetAdapter();
            if (!snap && (adapter == null || adapter is IUIBatchedAnimationAdapter)
                && _timeline.TryGetParallelTiming(out var timing))
                return StartBatch(version, in timing, adapter as IUIBatchedAnimationAdapter, unscaled);

            return Run(version, snap, unscaled, adapter);
        }

        private UniTask StartBatch(int version, in UISequenceTimeline.ParallelTiming timing,
            IUIBatchedAnimationAdapter adapter, bool unscaled)
        {
            try
            {
                if (!_timeline.StartParallel()) return UniTask.CompletedTask;
                return UISequenceBatch.Enqueue(this, version, in timing, adapter, unscaled);
            }
            catch (Exception error)
            {
                FinishBatch(version);
                return UniTask.FromException(error);
            }
        }

        internal bool AdvanceBatch(int version, in UISequenceTimeline.ParallelTiming timing, float time, float progress,
            bool atStart, bool atEnd)
        {
            if (!IsCurrent(version)) return false;
            while (_nextMarkerTime <= time)
            {
                List<UISequenceTimeline.Marker> markers = _timeline.Markers;
                UISequenceTimeline.Marker marker = markers[_nextMarker++];
                _nextMarkerTime = _nextMarker < markers.Count ? markers[_nextMarker].Time : float.PositiveInfinity;
                if (!_timeline.SampleParallel(marker.Time, marker.ParallelProgress, marker.Time <= timing.Start,
                        marker.Time >= timing.End)) return false;
                marker.Action.callback.Invoke();
                if (!IsCurrent(version)) return false;
            }

            return _timeline.SampleParallel(time, progress, atStart, atEnd) && time < timing.Duration;
        }

        internal void FinishBatch(int version)
        {
            if (!_playing || version != _timeline.Revision) return;
            _timeline.Remember(_opening);
            _playing = false;
        }

        private async UniTask Run(int version, bool snap, bool unscaled, IUIAnimationAdapter adapter)
        {
            try
            {
                float duration = _timeline.Duration;
                if (!_timeline.Sample(snap ? duration : 0f)) return;
                if (snap)
                {
                    Finish();
                    InvokeMarkers(version, duration, true);
                    return;
                }

                int markerCount = _timeline.Markers.Count;
                if (_owner == null || (duration <= 0f && markerCount == 0)) return;
                double started = Now(unscaled);
                _started = started;
                _unscaled = unscaled;
                if (adapter != null && markerCount == 0)
                {
                    _playback = adapter.Create(new UIAnimationClips(_timeline, unscaled, requiresSampling: false));
                    if (_playback != null)
                    {
                        _automatic = true;
                        while (true)
                        {
                            await UniTask.Yield(PlayerLoopTiming.LastPreLateUpdate);
                            if (!IsCurrent(version)) return;
                            UIAnimationPlaybackStatus status = _playback.Status;
                            if (status == UIAnimationPlaybackStatus.Playing) continue;
                            if (status == UIAnimationPlaybackStatus.Completed) _adapterTime = duration;
                            return;
                        }
                    }
                }
                else
                {
                    _pendingAdapter = adapter;
                }

                while (true)
                {
                    await UniTask.Yield(PlayerLoopTiming.LastPreLateUpdate);
                    if (!IsCurrent(version)) return;

                    float time = Mathf.Min(duration, (float)(Now(unscaled) - started));
                    if (_nextMarker < markerCount && !InvokeMarkers(version, time, false)) return;
                    if (!Sample(version, time) || time >= duration) return;
                }
            }
            finally
            {
                if (version == _timeline.Revision && _playing) Finish();
            }
        }

        private bool InvokeMarkers(int version, float time, bool snap)
        {
            List<UISequenceTimeline.Marker> markers = _timeline.Markers;
            while (_nextMarker < markers.Count && markers[_nextMarker].Time <= time)
            {
                UISequenceTimeline.Marker marker = markers[_nextMarker++];
                if (snap && !marker.Action.invokeOnSnap) continue;
                if (!snap && !Sample(version, marker.Time)) return false;
                marker.Action.callback.Invoke();
                if (!IsCurrent(version)) return false;
            }
            return true;
        }

        private bool IsCurrent(int version) => version == _timeline.Revision && _owner != null;

        private bool Sample(int version, float time)
        {
            if (_pendingAdapter != null && time > 0f)
            {
                _playback = _pendingAdapter.Create(new UIAnimationClips(_timeline, _unscaled, requiresSampling: true));
                _pendingAdapter = null;
            }
            if (_playback == null) return _timeline.Sample(time);
            if (!_playback.Sample(time) || !IsCurrent(version)) return false;
            _adapterTime = time;
            return true;
        }

        private void Finish()
        {
            bool captureCurrent = _automatic && _adapterTime < _timeline.Duration;
            float time = captureCurrent ? Mathf.Min(_timeline.Duration, (float)(Now(_unscaled) - _started)) : _adapterTime;
            _timeline.Remember(_opening, time, captureCurrent);
            _playback?.Dispose();
            _playback = null;
            _pendingAdapter = null;
            _adapterTime = 0f;
            _automatic = false;
            _playing = false;
        }

        private static double Now(bool unscaled) => unscaled ? Time.unscaledTimeAsDouble : Time.timeAsDouble;

        private static IUIAnimationAdapter GetAdapter()
        {
            return AppServices.TryGet<IUIService>(out var service) && service is UIService ui
                ? ui.AnimationAdapter
                : null;
        }
    }
}
