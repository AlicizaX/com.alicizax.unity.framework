using AlicizaX;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Game Framework/Audio/Audio Emitter")]
    public sealed class AudioEmitter : MonoBehaviour
    {
        private const int GizmoCircleSegments = 96;
        private const int GizmoLatitudeCount = 4;

        private enum AudioEmitterClipMode
        {
            Address = 0,
            Clip = 1
        }

        [Header("Playback")]
        [SerializeField] private AudioType m_AudioType = AudioType.Ambient;
        [SerializeField] private AudioEmitterClipMode m_ClipMode = AudioEmitterClipMode.Address;
        [SerializeField] private string m_Address = string.Empty;
        [SerializeField] private AudioClip m_Clip;
        [SerializeField] private bool m_PlayOnEnable = true;
        [SerializeField] private bool m_Loop = true;
        [SerializeField, Range(0f, 1f)] private float m_Volume = 1f;
        [SerializeField] private bool m_Async = true;
        [SerializeField, HideInInspector] private bool m_CacheClip = true;
        [SerializeField, HideInInspector] private bool m_CachePolicyMigrated;
        [SerializeField] private AudioCachePolicy m_CachePolicy = AudioCachePolicy.Ttl;
        [SerializeField] private bool m_StopWithFadeout = true;

        [Header("Spatial")]
        [SerializeField] private bool m_FollowSelf = true;
        [SerializeField] private Vector3 m_FollowOffset = Vector3.zero;
        [SerializeField, Range(0f, 1f)] private float m_SpatialBlend = 1f;
        [SerializeField] private AudioRolloffMode m_RolloffMode = AudioRolloffMode.Logarithmic;
        [SerializeField, Min(0f)] private float m_MinDistance = 2f;
        [SerializeField, Min(0f)] private float m_MaxDistance = 30f;

        [Header("Trigger")]
        [SerializeField] private bool m_UseTriggerRange = false;
        [SerializeField, Min(0f)] private float m_TriggerRange = 10f;
        [SerializeField, Min(0f)] private float m_TriggerHysteresis = 0.5f;

        [Header("Gizmos")]
        [SerializeField] private bool m_DrawGizmos = true;
        [SerializeField] private bool m_DrawOnlyWhenSelected = true;
        [SerializeField] private Color m_TriggerColor = new Color(0.2f, 0.9f, 1f, 0.9f);
        [SerializeField] private Color m_MinDistanceColor = new Color(1f, 0.9f, 0.2f, 0.9f);
        [SerializeField] private Color m_MaxDistanceColor = new Color(1f, 0.45f, 0.05f, 0.9f);

        private AudioService _audioService;
        private Transform _cachedTransform;
        private AudioHandle _handle;
        private bool _insideTriggerRange;

        public AudioHandle Handle => _handle;
        public bool IsPlaying => _audioService != null && !_audioService.Disposed && _audioService.GetState(_handle) != AudioPlaybackState.None;

        private void Awake()
        {
            MigrateCachePolicy();
            _cachedTransform = transform;
        }

        private void OnEnable()
        {
            TryBindService();

            if (m_PlayOnEnable && !m_UseTriggerRange)
            {
                StartPlayback();
            }
        }

        private void Update()
        {
            if (!m_UseTriggerRange)
            {
                return;
            }

            if (!TryBindService())
            {
                return;
            }

            bool playing = IsPlaying;
            if (!playing && !_insideTriggerRange && !HasPlayableAsset())
            {
                return;
            }

            Transform listener = _audioService.ListenerTransform;
            if (listener == null)
            {
                _insideTriggerRange = false;
                StopPlayback();
                return;
            }

            Vector3 offset = listener.position - _cachedTransform.position;
            float range = playing ? m_TriggerRange + m_TriggerHysteresis : m_TriggerRange;
            float sqrRange = range * range;

            if (offset.sqrMagnitude <= sqrRange)
            {
                if (!_insideTriggerRange || (m_Loop && !playing))
                {
                    _insideTriggerRange = true;
                    StartPlayback();
                }
            }
            else
            {
                _insideTriggerRange = false;
                StopPlayback();
            }
        }

        private void OnDisable()
        {
            StopPlayback();
            _audioService = null;
            _insideTriggerRange = false;
        }

        public void Play()
        {
            StartPlayback();
        }

        public void Stop()
        {
            StopPlayback();
        }

        /// <summary>
        /// 取得可用的服务。缓存的服务已释放（服务被重建）时重新获取，
        /// 并丢弃旧服务签发的句柄，否则会一直引用旧服务，旧句柄还可能误指新服务里的声源。
        /// </summary>
        private bool TryBindService()
        {
            if (_audioService != null && !_audioService.Disposed)
            {
                return true;
            }

            _handle = AudioHandle.None;
            return AppServices.TryGet(out _audioService);
        }

        private void StartPlayback()
        {
            if (!TryBindService() || IsPlaying || !HasPlayableAsset())
            {
                return;
            }

            float maxDistance = m_MaxDistance >= m_MinDistance ? m_MaxDistance : m_MinDistance;
            AudioPlayDesc desc = m_ClipMode == AudioEmitterClipMode.Clip
                ? AudioPlayDesc.Clip(m_AudioType, m_Clip)
                : AudioPlayDesc.Address(m_AudioType, m_Address);
            desc = m_FollowSelf
                ? desc.Follow(_cachedTransform, m_FollowOffset)
                : desc.At(_cachedTransform != null ? _cachedTransform.position : transform.position);
            desc = desc.Looping(m_Loop)
                .WithVolume(m_Volume)
                .WithSpatial(new AudioSpatialOptions(m_SpatialBlend, m_MinDistance, maxDistance, m_RolloffMode))
                .WithLoadMode(m_Async ? AudioLoadMode.Async : AudioLoadMode.Auto)
                .WithCache(m_CachePolicy);
            _handle = _audioService.Play(in desc);
        }

        private void StopPlayback()
        {
            if (_audioService != null && !_audioService.Disposed)
            {
                _audioService.Stop(_handle, m_StopWithFadeout ? AudioFade.PlayDefault : AudioFade.Immediate);
            }

            _handle = AudioHandle.None;
        }

        private void MigrateCachePolicy()
        {
            if (m_CachePolicyMigrated)
            {
                return;
            }

            m_CachePolicy = m_CacheClip ? AudioCachePolicy.Ttl : AudioCachePolicy.None;
            m_CachePolicyMigrated = true;
        }

        private bool HasPlayableAsset()
        {
            return m_ClipMode == AudioEmitterClipMode.Clip
                ? m_Clip != null
                : !string.IsNullOrEmpty(m_Address);
        }

        private void OnValidate()
        {
            MigrateCachePolicy();
            if (m_MaxDistance < m_MinDistance)
            {
                m_MaxDistance = m_MinDistance;
            }
        }

        private void OnDrawGizmos()
        {
            if (!m_DrawOnlyWhenSelected)
            {
                DrawEmitterGizmos();
            }
        }

        private void OnDrawGizmosSelected()
        {
            if (m_DrawOnlyWhenSelected)
            {
                DrawEmitterGizmos();
            }
        }

        private void DrawEmitterGizmos()
        {
            if (!m_DrawGizmos)
            {
                return;
            }

            Vector3 position = transform.position;
            if (_cachedTransform != null)
            {
                position = _cachedTransform.position;
            }

            if (m_UseTriggerRange)
            {
                DrawDistanceSphere(position, m_TriggerRange, m_TriggerColor);
            }

            DrawDistanceSphere(position, m_MinDistance, m_MinDistanceColor);
            DrawDistanceSphere(position, m_MaxDistance, m_MaxDistanceColor);
        }

        private static void DrawDistanceSphere(in Vector3 center, float radius, Color color)
        {
            if (radius <= 0f)
            {
                return;
            }

            Color previousColor = Gizmos.color;
            Gizmos.color = color;
            DrawCircle(center, Vector3.right, Vector3.forward, radius);
            DrawCircle(center, Vector3.right, Vector3.up, radius);
            DrawCircle(center, Vector3.forward, Vector3.up, radius);

            Color guideColor = color;
            guideColor.a *= 0.45f;
            Gizmos.color = guideColor;
            for (int i = 1; i <= GizmoLatitudeCount; i++)
            {
                float normalized = i / (float)(GizmoLatitudeCount + 1);
                float angle = normalized * Mathf.PI * 0.5f;
                float y = Mathf.Sin(angle) * radius;
                float ringRadius = Mathf.Cos(angle) * radius;

                DrawCircle(center + Vector3.up * y, Vector3.right, Vector3.forward, ringRadius);
                DrawCircle(center - Vector3.up * y, Vector3.right, Vector3.forward, ringRadius);
                DrawCircle(center + Vector3.right * y, Vector3.forward, Vector3.up, ringRadius);
                DrawCircle(center - Vector3.right * y, Vector3.forward, Vector3.up, ringRadius);
            }

            Gizmos.color = previousColor;
        }

        private static void DrawCircle(in Vector3 center, in Vector3 axisA, in Vector3 axisB, float radius)
        {
            Vector3 previous = center + axisA * radius;
            for (int i = 1; i <= GizmoCircleSegments; i++)
            {
                float radians = i * (Mathf.PI * 2f / GizmoCircleSegments);
                Vector3 next = center + (axisA * Mathf.Cos(radians) + axisB * Mathf.Sin(radians)) * radius;
                Gizmos.DrawLine(previous, next);
                previous = next;
            }
        }
    }
}
