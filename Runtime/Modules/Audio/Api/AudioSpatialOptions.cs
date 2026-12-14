using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 3D 参数。通过 <see cref="AudioPlayDesc.WithSpatial"/> 传入时覆盖分类配置。
    /// </summary>
    public struct AudioSpatialOptions
    {
        public float SpatialBlend;
        public float MinDistance;
        public float MaxDistance;
        public AudioRolloffMode RolloffMode;

        public AudioSpatialOptions(float spatialBlend, float minDistance, float maxDistance, AudioRolloffMode rolloffMode = AudioRolloffMode.Logarithmic)
        {
            SpatialBlend = spatialBlend;
            MinDistance = minDistance;
            MaxDistance = maxDistance;
            RolloffMode = rolloffMode;
        }
    }
}
