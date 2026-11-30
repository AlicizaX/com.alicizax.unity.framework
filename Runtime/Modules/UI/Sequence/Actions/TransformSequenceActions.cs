using System;
using UnityEngine;
using UnityEngine.Scripting;

namespace AlicizaX.UI.Runtime
{
    [Serializable, Preserve, UISequenceActionMenu("Transform / Local Position")]
    internal sealed class UISequencePositionAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z" };

        public override Type TargetType => typeof(Transform);
        public override string PropertyKey => "m_LocalPosition";
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalPosition;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector3;
        public override string[] PreviewPropertyPaths => Paths;

        protected override bool Supports(Component target) => target is not RectTransform;

        public override Vector4 Read(Component target) => ((Transform)target).localPosition;

        public override void Write(Component target, Vector4 value) => ((Transform)target).localPosition = value;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) => original + value;
    }

    [Serializable, Preserve, UISequenceActionMenu("Transform / Local Scale")]
    internal sealed class UISequenceScaleAction : UISequencePropertyAction
    {
        private static readonly string[] Paths = { "m_LocalScale.x", "m_LocalScale.y", "m_LocalScale.z" };

        public override Type TargetType => typeof(Transform);
        public override string PropertyKey => "m_LocalScale";
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalScale;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector3;
        public override string[] PreviewPropertyPaths => Paths;
        public override Vector4 DefaultValue => new(1f, 1f, 1f, 0f);

        public override Vector4 Read(Component target) => ((Transform)target).localScale;

        public override void Write(Component target, Vector4 value) => ((Transform)target).localScale = value;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            Vector4.Scale(original, value);
    }

    [Serializable, Preserve, UISequenceActionMenu("Transform / Local Rotation")]
    internal sealed class UISequenceRotationAction : UISequencePropertyAction
    {
        private static readonly string[] Paths =
        {
            "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w",
        };

        public override Type TargetType => typeof(Transform);
        public override string PropertyKey => "m_LocalRotation";
        public override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalRotation;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector3;
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => Pack(((Transform)target).localRotation);

        public override void Write(Component target, Vector4 value) => ((Transform)target).localRotation = Unpack(value);

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            Pack(Unpack(original) * Quaternion.Euler(value));

        public override Vector4 Interpolate(Vector4 from, Vector4 to, float t) =>
            Pack(Quaternion.SlerpUnclamped(Unpack(from), Unpack(to), t));

        private static Vector4 Pack(Quaternion value) => new(value.x, value.y, value.z, value.w);

        private static Quaternion Unpack(Vector4 value) => new(value.x, value.y, value.z, value.w);
    }
}
