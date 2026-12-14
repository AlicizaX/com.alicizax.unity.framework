using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// Master 总线：音量与静音对应 <c>AudioListener.volume</c>，暂停对应 <c>AudioListener.pause</c>，
    /// Enabled、StopAll、Prewarm 作用于全部分类。可配置为静音时关闭移动端音频输出线程，默认关闭。
    /// </summary>
    internal sealed class AudioMasterBus : IAudioBus
    {
        private readonly AudioService _service;
        private readonly AudioPlatform _platform;
        private readonly bool _stopOutputWhenSilent;
        private AudioRamp _volume;
        private bool _muted;
        private bool _enabled = true;
        private bool _paused;
        private bool _outputStopped;
        private double _pausedDsp;

        internal AudioMasterBus(AudioService service, AudioPlatform platform, bool stopOutputWhenSilent)
        {
            _service = service;
            _platform = platform;
            _stopOutputWhenSilent = stopOutputWhenSilent && platform.HasMobileOutput;
            // 沿用当前的全局状态，服务释放时恢复为音量 1、不暂停
            _volume = new AudioRamp(Mathf.Clamp01(AudioListener.volume));
            _paused = AudioListener.pause;
        }

        internal bool OutputStopped => _outputStopped;

        public float Volume
        {
            get => _volume.Value;
            set
            {
                _volume = new AudioRamp(Mathf.Clamp01(value));
                ApplyListenerVolume();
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
                ApplyListenerVolume();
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
                AudioListener.pause = value;
                double dspNow = _platform.DspTime;
                if (value)
                {
                    _pausedDsp = dspNow;
                    return;
                }

                // AudioListener.pause 期间 dspTime 照常前进，所有声源的结束时间统一顺延
                double pausedFor = dspNow - _pausedDsp;
                if (pausedFor > 0d)
                {
                    _service.ShiftAllAgents(pausedFor);
                }
            }
        }

        public void FadeVolume(float target, float seconds)
        {
            _volume = new AudioRamp(_volume.Value, Mathf.Clamp01(target), seconds);
            if (!_volume.Active)
            {
                ApplyListenerVolume();
            }
        }

        public void StopAll(AudioFade fade = default) => _service.StopAllCategories(fade);

        public void Prewarm(int clipVoices, int streamVoices = 0) => _service.PrewarmAllCategories(clipVoices, streamVoices);

        internal void Update(float deltaTime)
        {
            if (!_paused && _volume.Advance(deltaTime))
            {
                ApplyListenerVolume();
            }
        }

        /// <summary>服务释放时恢复 Unity 的全局状态。</summary>
        internal void Restore()
        {
            _volume = new AudioRamp(_volume.Value);
            AudioListener.volume = 1f;
            AudioListener.pause = false;
            if (_outputStopped)
            {
                _outputStopped = false;
                _platform.StartMobileOutput();
            }
        }

        private void ApplyListenerVolume()
        {
            AudioListener.volume = _muted ? 0f : _volume.Value;
            if (!_stopOutputWhenSilent)
            {
                return;
            }

            bool silent = _muted || _volume.Value <= 0f;
            if (silent && !_outputStopped)
            {
                _outputStopped = true;
                _platform.StopMobileOutput();
            }
            else if (!silent && _outputStopped)
            {
                _outputStopped = false;
                _platform.StartMobileOutput();
            }
        }
    }
}
