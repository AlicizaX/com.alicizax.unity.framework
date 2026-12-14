using System;
using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    public enum UISequenceBindingMode
    {
        Manual,
        FollowHolder,
    }

    [Serializable]
    internal sealed class UISequenceClip
    {
        [SerializeField] internal bool enabled = true;
        [SerializeField] internal Component target;
        [SerializeField] internal float start;
        [SerializeField] internal float duration = 0.25f;
        [SerializeField] internal UITransitionEase ease = UITransitionEase.OutQuad;
        [SerializeField] internal AnimationCurve curve = AnimationCurve.Linear(0f, 0f, 1f, 1f);
        [SerializeReference] internal UISequenceAction action;
    }
}
