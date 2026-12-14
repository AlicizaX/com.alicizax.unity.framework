using UnityEngine;
using UnityEngine.Audio;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 分类总线：Mixer 暴露的音量参数加两个声源池。
    /// <code>
    /// AudioCategory (IAudioBus)
    ///  ├─ AudioVoicePool ClipPool     ← Clip / Address / Resource
    ///  └─ AudioVoicePool StreamPool   ← 两种流；无流通道时为 null
    /// </code>
    /// </summary>
    internal sealed class AudioCategory : IAudioBus
    {
        // 换算分贝时的下限，对应 -80dB
        private const float MinLinearVolume = 0.0001f;
        internal const float MutedDecibels = -80f;

        private static readonly string[] DefaultVolumeParameters =
        {
            "SoundVolume",
            "UISoundVolume",
            "MusicVolume",
            "VoiceVolume",
            "AmbientVolume"
        };

        private static readonly string[] RootNames =
        {
            "Audio Category - Sound",
            "Audio Category - UISound",
            "Audio Category - Music",
            "Audio Category - Voice",
            "Audio Category - Ambient"
        };

        private readonly AudioMixer _mixer;
        private readonly string _volumeParameter;
        private AudioRamp _volume;
        private bool _muted;
        private bool _enabled = true;
        private bool _paused;

        internal AudioCategory(AudioService service, AudioGroupConfig config, AudioMixer mixer, Transform serviceRoot,
            int globalIndexOffset, int streamCount)
        {
            _mixer = mixer;
            Config = config;
            Type = config.AudioType;
            _volumeParameter = string.IsNullOrEmpty(config.ExposedVolumeParameter)
                ? DefaultVolumeParameters[(int)config.AudioType]
                : config.ExposedVolumeParameter;
            _muted = config.Mute;
            InstanceRoot = new GameObject(RootNames[(int)config.AudioType]).transform;
            InstanceRoot.SetParent(serviceRoot, false);
            Volume = config.Volume;

            ClipPool = new AudioVoicePool(service, this, AudioVoiceKind.Clip, config.MaxSourceCount, config.InitialSourceCount, globalIndexOffset);
            if (streamCount > 0)
            {
                StreamPool = new AudioVoicePool(service, this, AudioVoiceKind.Stream, streamCount,
                    Mathf.Min(config.InitialStreamCount, streamCount), globalIndexOffset + config.MaxSourceCount);
            }
        }

        internal AudioType Type { get; }
        internal Transform InstanceRoot { get; private set; }
        internal AudioGroupConfig Config { get; }
        internal AudioVoicePool ClipPool { get; }

        /// <summary>MaxStreamCount 为 0 或平台不支持流时为 null。</summary>
        internal AudioVoicePool StreamPool { get; }

        internal int CreatedCount => ClipPool.CreatedCount + (StreamPool != null ? StreamPool.CreatedCount : 0);
        internal int ActiveCount => ClipPool.ActiveCount + (StreamPool != null ? StreamPool.ActiveCount : 0);
        internal int Capacity => ClipPool.Capacity + (StreamPool != null ? StreamPool.Capacity : 0);

        /// <summary>写入 Mixer 的分贝值。</summary>
        internal float AppliedDecibels { get; private set; }

        public float Volume
        {
            get => _volume.Value;
            set
            {
                _volume = new AudioRamp(Mathf.Clamp01(value));
                ApplyMixerVolume();
            }
        }

        public bool Muted
        {
            get => _muted;
            set
            {
                if (_muted == value)
                {
                    return;
                }

                _muted = value;
                ApplyMixerVolume();
            }
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                {
                    return;
                }

                _enabled = value;
                ApplyMixerVolume();
                if (!value)
                {
                    StopAll(AudioFade.Immediate);
                }
            }
        }

        public bool Paused
        {
            get => _paused;
            set
            {
                if (_paused == value)
                {
                    return;
                }

                _paused = value;
                ClipPool.SetBusPaused(value);
                StreamPool?.SetBusPaused(value);
            }
        }

        public void FadeVolume(float target, float seconds)
        {
            _volume = new AudioRamp(_volume.Value, Mathf.Clamp01(target), seconds);
            if (!_volume.Active)
            {
                ApplyMixerVolume();
            }
        }

        public void StopAll(AudioFade fade = default)
        {
            ClipPool.StopAll(fade);
            StreamPool?.StopAll(fade);
        }

        public void Prewarm(int clipVoices, int streamVoices = 0)
        {
            ClipPool.Prewarm(clipVoices);
            StreamPool?.Prewarm(streamVoices);
        }

        internal AudioVoicePool PoolFor(bool stream) => stream ? StreamPool : ClipPool;

        internal void Update(float deltaTime, float now, double dspNow, Transform listener)
        {
            if (!_paused && _volume.Advance(deltaTime))
            {
                ApplyMixerVolume();
            }

            ClipPool.Update(deltaTime, now, dspNow, listener);
            StreamPool?.Update(deltaTime, now, dspNow, listener);
        }

        internal void ShiftTime(double seconds)
        {
            ClipPool.ShiftTime(seconds);
            StreamPool?.ShiftTime(seconds);
        }

        internal void OnAudioReset(double dspNow, int sampleRate)
        {
            ClipPool.OnAudioReset(dspNow, sampleRate);
            StreamPool?.OnAudioReset(dspNow, sampleRate);
        }

        internal bool TryGetAgent(int index, out AudioAgent agent)
        {
            // 调试索引与全局句柄索引布局相同：[0, ClipCapacity) 为 clip 声源，其后为流声源
            if (index < ClipPool.Capacity)
            {
                return ClipPool.TryGetAgent(index, out agent);
            }

            agent = null;
            return StreamPool != null && StreamPool.TryGetAgent(index - ClipPool.Capacity, out agent);
        }

        internal void FillDebugInfo(AudioCategoryDebugInfo info)
        {
            info.Type = Type;
            info.Enabled = _enabled;
            info.Muted = _muted;
            info.Paused = _paused;
            info.Volume = _volume.Value;
            info.Capacity = Capacity;
            info.CreatedCount = CreatedCount;
            info.ActiveCount = ActiveCount;
            info.FreeCount = CreatedCount - ActiveCount;
            info.StreamCapacity = StreamPool != null ? StreamPool.Capacity : 0;
            info.StreamActiveCount = StreamPool != null ? StreamPool.ActiveCount : 0;
        }

        internal void StopAllImmediate()
        {
            ClipPool.Shutdown();
            StreamPool?.Shutdown();
        }

        internal void DestroyRoot()
        {
            if (InstanceRoot != null)
            {
                if (Application.isPlaying)
                {
                    Object.Destroy(InstanceRoot.gameObject);
                }
                else
                {
                    Object.DestroyImmediate(InstanceRoot.gameObject);
                }
            }

            InstanceRoot = null;
        }

        private void ApplyMixerVolume()
        {
            AppliedDecibels = _enabled && !_muted ? Mathf.Log10(Mathf.Max(_volume.Value, MinLinearVolume)) * 20f : MutedDecibels;
            _mixer.SetFloat(_volumeParameter, AppliedDecibels);
        }
    }
}
