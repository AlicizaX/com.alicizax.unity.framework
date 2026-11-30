using System;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.UI;

namespace AlicizaX.UI.Runtime
{
    [Serializable, Preserve, UISequenceActionMenu("CanvasGroup / Fade")]
    internal sealed class UISequenceCanvasGroupAlphaAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_Alpha" };

        public override Type TargetType => typeof(CanvasGroup);
        public override string PropertyKey => "m_Alpha";
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.CanvasGroupAlpha;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Float;
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => new(((CanvasGroup)target).alpha, 0f, 0f, 0f);

        public override void Write(Component target, Vector4 value) => ((CanvasGroup)target).alpha = Mathf.Clamp01(value.x);

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            new(Mathf.Clamp01(value.x), 0f, 0f, 0f);
    }

    [Serializable]
    internal abstract class UISequenceGraphicAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_Color.r", "m_Color.g", "m_Color.b", "m_Color.a" };

        public override Type TargetType => typeof(Graphic);
        public override string PropertyKey => "m_Color";
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => ((Graphic)target).color;

        public override void Write(Component target, Vector4 value)
        {
            value.w = Mathf.Clamp01(value.w);
            ((Graphic)target).color = value;
        }
    }

    [Serializable, Preserve, UISequenceActionMenu("Graphic / Color")]
    internal sealed class UISequenceGraphicColorAction : UISequenceGraphicAction
    {
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.GraphicColor;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Color;
        public override Vector4 DefaultValue => Vector4.one;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            new(value.x, value.y, value.z, Mathf.Clamp01(value.w));
    }

    [Serializable, Preserve, UISequenceActionMenu("Graphic / Fade")]
    internal sealed class UISequenceGraphicAlphaAction : UISequenceGraphicAction
    {
        private static readonly string[] Paths = { "m_Color.a" };

        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.GraphicAlpha;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Float;
        public override string[] PreviewPropertyPaths => Paths;

        internal override bool WritesFullValue => false;

        public override void Write(Component target, Vector4 value)
        {
            var graphic = (Graphic)target;
            Color color = graphic.color;
            color.a = Mathf.Clamp01(value.w);
            graphic.color = color;
        }

        internal override Vector4 MergeWrittenValue(Vector4 value, Vector4 current) =>
            new(current.x, current.y, current.z, value.w);

        public override Vector4 ResolveOriginal(Vector4 original, Vector4 reference) =>
            MergeWrittenValue(original, reference);

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            new(reference.x, reference.y, reference.z, Mathf.Clamp01(value.x));
    }

    [Serializable, Preserve, UISequenceActionMenu("Image / Fill Amount")]
    internal sealed class UISequenceFillAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_FillAmount" };

        public override Type TargetType => typeof(Image);
        public override string PropertyKey => "m_FillAmount";
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.ImageFillAmount;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Float;
        public override string[] PreviewPropertyPaths => Paths;

        protected override bool Supports(Component target) => ((Image)target).type == Image.Type.Filled;

        public override Vector4 Read(Component target) => new(((Image)target).fillAmount, 0f, 0f, 0f);

        public override void Write(Component target, Vector4 value) => ((Image)target).fillAmount = value.x;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            new(Mathf.Clamp01(value.x), 0f, 0f, 0f);
    }
}
