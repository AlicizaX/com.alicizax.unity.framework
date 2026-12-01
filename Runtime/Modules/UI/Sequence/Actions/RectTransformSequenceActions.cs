using System;
using UnityEngine;
using UnityEngine.Scripting;

namespace AlicizaX.UI.Runtime
{
    [Serializable, Preserve, UISequenceActionMenu("RectTransform / Anchored Position")]
    internal sealed class UISequenceAnchoredPositionAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_AnchoredPosition.x", "m_AnchoredPosition.y" };

        public override Type TargetType => typeof(RectTransform);
        public override string PropertyKey => "m_AnchoredPosition";
        internal override UIAnimationProperty AnimationProperty => UIAnimationProperty.AnchoredPosition;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector2;
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => ((RectTransform)target).anchoredPosition;

        public override void Write(Component target, Vector4 value) => ((RectTransform)target).anchoredPosition = value;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) => original + value;
    }

    [Serializable, Preserve, UISequenceActionMenu("RectTransform / Size Delta")]
    internal sealed class UISequenceSizeAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_SizeDelta.x", "m_SizeDelta.y" };

        public override Type TargetType => typeof(RectTransform);
        public override string PropertyKey => "m_SizeDelta";
        internal override UIAnimationProperty AnimationProperty => UIAnimationProperty.SizeDelta;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector2;
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => ((RectTransform)target).sizeDelta;

        public override void Write(Component target, Vector4 value) => ((RectTransform)target).sizeDelta = value;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) => original + value;
    }
}
