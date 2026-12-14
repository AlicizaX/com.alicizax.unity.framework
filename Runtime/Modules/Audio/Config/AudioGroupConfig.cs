using System;
using UnityEngine;
using UnityEngine.Audio;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 一个分类的配置。带序列化版本号，旧数据在 <see cref="OnAfterDeserialize"/> 中迁移；
    /// 以后修改字段时加 <c>[FormerlySerializedAs]</c> 并在此补充迁移。
    /// </summary>
    [Serializable]
    public sealed class AudioGroupConfig : ISerializationCallbackReceiver
    {
        /// <summary>版本 1 新增流通道（MaxStreamCount、InitialStreamCount）。</summary>
        internal const int CurrentVersion = 1;

        /// <summary>从版本 0 迁移时 Voice 分类的流通道数。</summary>
        internal const int DefaultVoiceStreamCount = 4;

        [SerializeField] private string m_Name = null;
        [SerializeField] private AudioMixerGroup m_MixerGroup = null;
        [SerializeField] private bool m_Mute = false;
        [SerializeField, Range(0f, 1f)] private float m_Volume = 1f;
        [SerializeField, Min(0)] private int m_InitialSourceCount = 2;
        [SerializeField, Min(1)] private int m_MaxSourceCount = 8;
        [SerializeField, Min(0)] private int m_InitialStreamCount = 0;
        [SerializeField, Min(0)] private int m_MaxStreamCount = 0;
        [SerializeField, HideInInspector] private int m_SerializedVersion = 0;
        [SerializeField] private string m_ExposedVolumeParameter = null;
        [SerializeField, Range(0f, 1f)] private float m_SpatialBlend = 1f;
        [SerializeField, Range(0f, 5f)] private float m_DopplerLevel = 1f;
        [SerializeField, Range(0f, 360f)] private float m_Spread = 0f;
        [SerializeField, Range(0, 256)] private int m_SourcePriority = 128;
        [SerializeField, Range(0f, 1.1f)] private float m_ReverbZoneMix = 1f;
        [SerializeField] private bool m_OcclusionEnabled = false;
        [SerializeField] private LayerMask m_OcclusionMask = ~0;
        [SerializeField, Min(0.02f)] private float m_OcclusionCheckInterval = 0.12f;
        [SerializeField, Range(500f, 22000f)] private float m_OcclusionLowPassCutoff = 1200f;
        [SerializeField, Range(0f, 1f)] private float m_OcclusionVolumeMultiplier = 0.55f;

        public AudioType AudioType;
        public AudioRolloffMode audioRolloffMode = AudioRolloffMode.Logarithmic;
        public float minDistance = 1f;
        public float maxDistance = 500f;

        public string Name => m_Name;
        public AudioMixerGroup MixerGroup => m_MixerGroup;

        /// <summary>初始静音，静音期间照常播放。</summary>
        public bool Mute => m_Mute;

        public float Volume => m_Volume;
        public int InitialSourceCount => Mathf.Clamp(m_InitialSourceCount, 0, MaxSourceCount);
        public int MaxSourceCount => m_MaxSourceCount > 0 ? m_MaxSourceCount : 1;

        /// <summary>流通道上限的配置值，实际生效值见 <see cref="GetEffectiveMaxStreamCount"/>。</summary>
        public int MaxStreamCount => m_MaxStreamCount > 0 ? m_MaxStreamCount : 0;

        public int InitialStreamCount => Mathf.Clamp(m_InitialStreamCount, 0, MaxStreamCount);
        public int SerializedVersion => m_SerializedVersion;
        public string ExposedVolumeParameter => m_ExposedVolumeParameter;
        public float SpatialBlend => m_SpatialBlend;
        public float DopplerLevel => m_DopplerLevel;
        public float Spread => m_Spread;
        public int SourcePriority => m_SourcePriority;
        public float ReverbZoneMix => m_ReverbZoneMix;
        public bool OcclusionEnabled => m_OcclusionEnabled;
        public LayerMask OcclusionMask => m_OcclusionMask;
        public float OcclusionCheckInterval => m_OcclusionCheckInterval;
        public float OcclusionLowPassCutoff => m_OcclusionLowPassCutoff;
        public float OcclusionVolumeMultiplier => m_OcclusionVolumeMultiplier;
        public AudioRolloffMode RolloffMode => audioRolloffMode;
        public float MinDistance => minDistance;
        public float MaxDistance => maxDistance;

        /// <summary>套用平台能力后的流通道数，平台不支持流时为 0。</summary>
        internal int GetEffectiveMaxStreamCount(bool streamsSupported) => streamsSupported ? MaxStreamCount : 0;

        void ISerializationCallbackReceiver.OnBeforeSerialize()
        {
        }

        void ISerializationCallbackReceiver.OnAfterDeserialize()
        {
            Migrate();
        }

        /// <summary>把旧版本数据迁移到 <see cref="CurrentVersion"/>，已是最新版本时不做任何事。</summary>
        internal void Migrate()
        {
            if (m_SerializedVersion >= CurrentVersion)
            {
                return;
            }

            if (m_SerializedVersion < 1)
            {
                // 旧版本没有流通道，只给需要实时语音的 Voice 分类开启
                m_MaxStreamCount = AudioType == AudioType.Voice ? DefaultVoiceStreamCount : 0;
                m_InitialStreamCount = 0;
            }

            m_SerializedVersion = CurrentVersion;
        }

        internal void SetDefaults(AudioType type, string name, string exposedVolumeParameter, int maxSourceCount, float spatialBlend,
            bool occlusionEnabled, int maxStreamCount)
        {
            AudioType = type;
            m_Name = name;
            m_Mute = false;
            m_Volume = 1f;
            m_MaxSourceCount = maxSourceCount;
            m_InitialSourceCount = GetDefaultInitialSourceCount(type, maxSourceCount);
            m_MaxStreamCount = maxStreamCount;
            m_InitialStreamCount = 0;
            m_SerializedVersion = CurrentVersion;
            m_ExposedVolumeParameter = exposedVolumeParameter;
            m_SpatialBlend = spatialBlend;
            m_DopplerLevel = 1f;
            m_Spread = 0f;
            m_SourcePriority = type == AudioType.Music ? 32 : 128;
            m_ReverbZoneMix = 1f;
            m_OcclusionEnabled = occlusionEnabled;
            m_OcclusionMask = ~0;
            m_OcclusionCheckInterval = 0.12f;
            m_OcclusionLowPassCutoff = 1200f;
            m_OcclusionVolumeMultiplier = 0.55f;
            audioRolloffMode = AudioRolloffMode.Logarithmic;
            minDistance = type == AudioType.Music || type == AudioType.UISound ? 1f : 2f;
            maxDistance = type == AudioType.Music || type == AudioType.UISound ? 25f : 80f;
        }

        internal void EnsureSourceCounts()
        {
            if (m_MaxSourceCount <= 0)
            {
                m_MaxSourceCount = 1;
            }

            m_InitialSourceCount = Mathf.Clamp(m_InitialSourceCount, 0, m_MaxSourceCount);
            if (m_MaxStreamCount < 0)
            {
                m_MaxStreamCount = 0;
            }

            m_InitialStreamCount = Mathf.Clamp(m_InitialStreamCount, 0, m_MaxStreamCount);
        }

        private static int GetDefaultInitialSourceCount(AudioType type, int maxSourceCount)
        {
            int initial;
            switch (type)
            {
                case AudioType.Sound:
                    initial = 4;
                    break;
                case AudioType.Music:
                    initial = 1;
                    break;
                default:
                    initial = 2;
                    break;
            }

            return Mathf.Clamp(initial, 0, maxSourceCount);
        }
    }
}
