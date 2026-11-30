using System;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    public interface IUIAnimationAdapter
    {
        IUIAnimationPlayback Create(UIAnimationClips clips);
    }

    public interface IUIBatchedAnimationAdapter : IUIAnimationAdapter
    {
        IUIAnimationBatchClock CreateBatchClock(float duration, bool useUnscaledTime);
    }

    public interface IUIAnimationBatchClock : IDisposable
    {
        bool TryGetTime(out float time);
    }

    public interface IUIAnimationPlayback : IDisposable
    {
        UIAnimationPlaybackStatus Status { get; }
        bool Sample(float time);
    }

    public enum UIAnimationPlaybackStatus
    {
        Playing,
        Completed,
        Stopped,
    }

    public readonly struct UIAnimationClips
    {
        private readonly UISequenceTimeline _timeline;

        internal UIAnimationClips(UISequenceTimeline timeline, bool useUnscaledTime, bool requiresSampling)
        {
            _timeline = timeline;
            UseUnscaledTime = useUnscaledTime;
            RequiresSampling = requiresSampling;
        }

        public int Count => _timeline.AnimationClipCount;
        public bool HasOneClipPerTrack => _timeline.HasOneClipPerTrack;
        public bool UseUnscaledTime { get; }
        public bool RequiresSampling { get; }
        public UIAnimationClip this[int index] => _timeline.GetAnimationClip(index);
    }

    public readonly struct UIAnimationClip
    {
        public readonly Component Target;
        public readonly UISequencePropertyAction Action;
        public readonly Vector4 From;
        public readonly Vector4 To;
        public readonly float Start;
        public readonly float Duration;
        public readonly UITransitionEase Ease;

        internal UIAnimationClip(Component target, UISequencePropertyAction action, Vector4 from, Vector4 to,
            float start, float duration, UITransitionEase ease)
        {
            Target = target;
            Action = action;
            From = from;
            To = to;
            Start = start;
            Duration = duration;
            Ease = ease;
        }
    }
}
