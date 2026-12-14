namespace AlicizaX.Audio.Runtime
{
    /// <summary>线性淡变：每帧按固定速率逼近目标值。声源音量与包络、分类总线和 Master 共用。</summary>
    internal struct AudioRamp
    {
        public float Value;
        public float Target;
        public float Rate;

        /// <summary>静止在 <paramref name="value"/>。</summary>
        public AudioRamp(float value)
        {
            Value = value;
            Target = value;
            Rate = 0f;
        }

        /// <summary>从 <paramref name="from"/> 出发，<paramref name="seconds"/> 秒内匀速到达 <paramref name="target"/>。</summary>
        public AudioRamp(float from, float target, float seconds)
        {
            Value = from;
            Target = target;
            Rate = seconds > 0f ? System.Math.Abs(target - from) / seconds : 0f;
            if (Rate <= 0f)
            {
                Value = target;
            }
        }

        public bool Active => Rate > 0f;

        /// <summary>推进一帧。返回 true 表示本帧仍在淡变（值可能已变化）；到达目标后 <see cref="Active"/> 变为 false。</summary>
        public bool Advance(float deltaTime)
        {
            if (Rate <= 0f)
            {
                return false;
            }

            float step = Rate * deltaTime;
            float remaining = Target - Value;
            if (remaining > step)
            {
                Value += step;
            }
            else if (remaining < -step)
            {
                Value -= step;
            }
            else
            {
                Value = Target;
                Rate = 0f;
            }

            return true;
        }
    }
}
