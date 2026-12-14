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
        internal override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalPosition;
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
        internal override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalScale;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector3;
        public override string[] PreviewPropertyPaths => Paths;
        public override Vector4 DefaultValue => new(1f, 1f, 1f, 0f);

        public override Vector4 Read(Component target) => ((Transform)target).localScale;

        public override void Write(Component target, Vector4 value) => ((Transform)target).localScale = value;

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) =>
            Vector4.Scale(original, value);
    }

    /// <summary>
    /// 按欧拉角（度）逐分量线性插值，可以转过 180° 以上或多圈；数值是相对原角度的偏移。
    /// 读回的欧拉角是由四元数换算的等价表示，因此按姿态而不是按数值判断是否仍是上次写入的值。
    /// </summary>
    [Serializable, Preserve, UISequenceActionMenu("Transform / Local Rotation")]
    internal sealed class UISequenceRotationAction : UISequencePropertyAction
    {
        private const float SamePoseDot = 1f - 1e-6f;

        private static readonly string[] Paths =
        {
            "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w",
        };

        public override Type TargetType => typeof(Transform);
        public override string PropertyKey => "m_LocalRotation";
        internal override UIAnimationProperty AnimationProperty => UIAnimationProperty.LocalEulerAngles;
        public override UISequenceValueFormat ValueFormat => UISequenceValueFormat.Vector3;
        public override string[] PreviewPropertyPaths => Paths;

        public override Vector4 Read(Component target) => ((Transform)target).localEulerAngles;

        public override void Write(Component target, Vector4 value) =>
            ((Transform)target).localRotation = Quaternion.Euler(value.x, value.y, value.z);

        public override Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) => original + value;

        internal override bool IsSameValue(Vector4 written, Vector4 current) =>
            Mathf.Abs(Quaternion.Dot(Quaternion.Euler(written.x, written.y, written.z),
                Quaternion.Euler(current.x, current.y, current.z))) > SamePoseDot;
    }
}
