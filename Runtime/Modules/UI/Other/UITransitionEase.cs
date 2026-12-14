using UnityEngine;

namespace AlicizaX.UI.Runtime
{
    /// <summary>
    /// 转场缓动。数值即序列化值，已有成员的数值不可改动；新成员只能追加新数值。
    /// </summary>
    public enum UITransitionEase
    {
        Linear = 0,
        InQuad = 1,
        OutQuad = 2,
        InOutQuad = 7,
        InCubic = 3,
        OutCubic = 4,
        InOutCubic = 5,
        InSine = 8,
        OutSine = 9,
        InOutSine = 10,
        InBack = 11,
        OutBack = 6,
        InOutBack = 12,
        OutElastic = 13,
        OutBounce = 14,

        /// <summary>按 AnimationCurve 求值，横轴为 0..1 的归一化时间，纵轴为插值进度（允许越界或回落）。</summary>
        Custom = 15,
    }

    /// <summary>全项目唯一的缓动求值实现；UI 转场、序列与 RecyclerView 列表项动画共用。</summary>
    public static class UITransitionEasing
    {
        private const float BackOvershoot = 1.70158f;
        private const float HalfPi = Mathf.PI * 0.5f;

        /// <summary>
        /// 仅 Custom 且曲线至少有一个关键帧时返回曲线，否则返回 null（Custom 随之按 Linear 求值）。
        /// 在配置解析时调用一次，逐帧求值不再检查关键帧数。
        /// </summary>
        public static AnimationCurve ResolveCurve(UITransitionEase ease, AnimationCurve curve) =>
            ease == UITransitionEase.Custom && curve != null && curve.length > 0 ? curve : null;

        /// <summary>curve 须是 <see cref="ResolveCurve"/> 的结果。</summary>
        public static float Evaluate(UITransitionEase ease, AnimationCurve curve, float t) =>
            curve != null ? curve.Evaluate(t) : Evaluate(ease, t);

        /// <summary>内置缓动在 t≤0、t≥1 时精确返回 0、1，调用方可据此直接取端点值；Custom 按 Linear 处理。</summary>
        public static float Evaluate(UITransitionEase ease, float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            switch (ease)
            {
                case UITransitionEase.InQuad:
                    return t * t;
                case UITransitionEase.OutQuad:
                {
                    float inv = 1f - t;
                    return 1f - inv * inv;
                }
                case UITransitionEase.InOutQuad:
                {
                    if (t < 0.5f) return 2f * t * t;
                    float inv = 2f - 2f * t;
                    return 1f - inv * inv * 0.5f;
                }
                case UITransitionEase.InCubic:
                    return t * t * t;
                case UITransitionEase.OutCubic:
                {
                    float inv = 1f - t;
                    return 1f - inv * inv * inv;
                }
                case UITransitionEase.InOutCubic:
                {
                    if (t < 0.5f) return 4f * t * t * t;
                    float inv = 2f - 2f * t;
                    return 1f - inv * inv * inv * 0.5f;
                }
                case UITransitionEase.InSine:
                    return 1f - Mathf.Cos(t * HalfPi);
                case UITransitionEase.OutSine:
                    return Mathf.Sin(t * HalfPi);
                case UITransitionEase.InOutSine:
                    return 0.5f - 0.5f * Mathf.Cos(t * Mathf.PI);
                case UITransitionEase.InBack:
                    return t * t * ((BackOvershoot + 1f) * t - BackOvershoot);
                case UITransitionEase.OutBack:
                {
                    float inv = t - 1f;
                    return 1f + inv * inv * ((BackOvershoot + 1f) * inv + BackOvershoot);
                }
                case UITransitionEase.InOutBack:
                {
                    const float overshoot = BackOvershoot * 1.525f;
                    float u = 2f * t;
                    if (u < 1f) return 0.5f * u * u * ((overshoot + 1f) * u - overshoot);
                    u -= 2f;
                    return 0.5f * (u * u * ((overshoot + 1f) * u + overshoot) + 2f);
                }
                case UITransitionEase.OutElastic:
                    return Mathf.Pow(2f, -10f * t) * Mathf.Sin((10f * t - 0.75f) * (2f * Mathf.PI / 3f)) + 1f;
                case UITransitionEase.OutBounce:
                    return OutBounce(t);
                default:
                    return t;
            }
        }

        private static float OutBounce(float t)
        {
            const float n = 7.5625f;
            const float d = 2.75f;
            if (t < 1f / d) return n * t * t;
            if (t < 2f / d)
            {
                t -= 1.5f / d;
                return n * t * t + 0.75f;
            }
            if (t < 2.5f / d)
            {
                t -= 2.25f / d;
                return n * t * t + 0.9375f;
            }
            t -= 2.625f / d;
            return n * t * t + 0.984375f;
        }
    }
}
