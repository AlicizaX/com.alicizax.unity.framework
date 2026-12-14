using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Scripting;

namespace AlicizaX.UI.Runtime
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class UISequenceActionMenuAttribute : Attribute
    {
        public UISequenceActionMenuAttribute(string path) => Path = path;

        public string Path { get; }
    }

    [Serializable]
    public abstract class UISequenceAction
    {
    }

    public enum UISequenceValueFormat
    {
        Float,
        Vector2,
        Vector3,
        Color,
    }

    /// <summary>
    /// 时间线直写快路径：动作必须写完整值（WritesFullValue）、线性插值，且 Write 只是一次对应属性赋值。
    /// 其余动作一律 Custom，走虚调用路径。
    /// </summary>
    internal enum UIAnimationProperty : byte
    {
        Custom,
        AnchoredPosition,
        SizeDelta,
        LocalPosition,
        LocalScale,
        CanvasGroupAlpha,
        GraphicColor,
        ImageFillAmount,
        LocalEulerAngles,
    }

    internal enum UISequenceStartValue
    {
        Original,
        Value,
        Previous,
    }

    internal enum UISequenceEndValue
    {
        Original,
        Value,
    }

    [Serializable]
    public abstract class UISequencePropertyAction : UISequenceAction
    {
        [SerializeField] internal UISequenceStartValue fromMode;
        [SerializeField] internal UISequenceEndValue toMode;
        [SerializeField] internal Vector4 fromValue;
        [SerializeField] internal Vector4 toValue;

        public abstract Type TargetType { get; }
        public abstract string PropertyKey { get; }
        public abstract UISequenceValueFormat ValueFormat { get; }
        public abstract string[] PreviewPropertyPaths { get; }

        internal virtual UIAnimationProperty AnimationProperty => UIAnimationProperty.Custom;

        public virtual Vector4 DefaultValue => Vector4.zero;

        internal bool CanBind(Component target) => MatchesTarget(target) && Supports(target);

        internal bool MatchesTarget(Component target) => target != null && TargetType.IsInstanceOfType(target);

        internal bool CanPlay(Component target) => target != null && Supports(target);

        protected virtual bool Supports(Component target) => true;

        public abstract Vector4 Read(Component target);
        public abstract void Write(Component target, Vector4 value);

        internal virtual bool WritesFullValue => true;

        /// <summary>目标当前值是否仍是上次写入的值。同一状态有多种表示的属性（如欧拉角）需要重写。</summary>
        internal virtual bool IsSameValue(Vector4 written, Vector4 current) => written == current;

        internal virtual Vector4 MergeWrittenValue(Vector4 value, Vector4 current) => value;

        public virtual Vector4 ResolveOriginal(Vector4 original, Vector4 reference) => original;

        public virtual Vector4 ResolveValue(Vector4 original, Vector4 reference, Vector4 value) => value;

        public virtual Vector4 Interpolate(Vector4 from, Vector4 to, float t) => Vector4.LerpUnclamped(from, to, t);
    }

    [Serializable, Preserve, UISequenceActionMenu("Callback / Event")]
    internal sealed class UISequenceCallbackAction : UISequenceAction
    {
        [SerializeField] internal UnityEvent callback = new();
        [SerializeField] internal bool invokeOnSnap;
    }
}
