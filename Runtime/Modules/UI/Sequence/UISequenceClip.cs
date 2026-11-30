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
        [SerializeReference] internal UISequenceAction action;
    }
}
