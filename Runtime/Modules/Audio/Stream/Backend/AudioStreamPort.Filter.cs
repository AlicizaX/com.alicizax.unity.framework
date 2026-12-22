#if !UNITY_WEBGL && (!ALICIZAX_AUDIO_GENERATOR || ALICIZAX_AUDIO_FORCE_FILTER)
using System;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// Filter 后端，用于 2022.3 ~ 6.2，6.3+ 定义 ALICIZAX_AUDIO_FORCE_FILTER 时也使用。
    /// 声源循环播放全 1 载波，Unity 照常处理混音、音量、声像与 3D 衰减，OnAudioFilterRead 中再乘上流的样本。
    /// </summary>
    internal sealed unsafe partial class AudioStreamPort
    {
        internal const AudioStreamBackend Backend = AudioStreamBackend.Filter;

        /// <summary>Filter 后端的实时代码运行在托管的 OnAudioFilterRead 中，不使用 Burst。</summary>
        internal const bool RealtimeBurst = false;

        private readonly AudioStreamHandoff _handoff = new AudioStreamHandoff();
        private AudioPlatform _platform;

        /// <summary>创建流声源时调用一次，须在添加低通之前，使端口排在滤波链前面。</summary>
        internal static AudioStreamPort Create(AudioSource source, AudioClip carrier, AudioPlatform platform)
        {
            AudioStreamPort port = source.gameObject.AddComponent<AudioStreamPort>();
            port._source = source;
            port._platform = platform;
            source.clip = carrier;
            source.loop = true;
            source.spatializePostEffects = true;
            return port;
        }

        /// <summary>音频线程调用；测试也直接调用以验证交接。</summary>
        internal void Process(float[] data, int channels) => _handoff.Process(data, channels);

        internal bool HasReadEnded(IntPtr token, int seq) => _handoff.HasReadEnded(seq);

        internal static void ReleaseDetachToken(IntPtr token)
        {
        }

        internal void OnAudioReset(int outputSampleRate, AudioClip carrier)
        {
            _handoff.OutputRate = outputSampleRate;
            RebindCarrier(carrier);
        }

        internal void RebindCarrier(AudioClip carrier)
        {
            if (carrier != null && _source != null && _source.clip != carrier)
            {
                _source.clip = carrier;
                _source.loop = true;
            }
        }

        // 空闲期间切换过设备时收不到恢复通知，所以每次挂流都重新取一次输出采样率
        private void AttachBackend(AudioRingHeader* ring)
        {
            _handoff.OutputRate = _platform.OutputSampleRate;
            _handoff.Attach(ring);
        }

        private void AttachBackend(IAudioStream reader)
        {
            _handoff.OutputRate = _platform.OutputSampleRate;
            _handoff.Attach(reader);
        }

        private bool DetachBackend(out IntPtr releaseToken, out int seq)
        {
            releaseToken = IntPtr.Zero;
            return _handoff.Detach(out seq);
        }

        private bool HasReaderEnded(IAudioStream reader) => _handoff.HasEnded(reader);

        private void ReleaseBackend()
        {
        }

        private void OnAudioFilterRead(float[] data, int channels) => _handoff.Process(data, channels);
    }
}
#endif
