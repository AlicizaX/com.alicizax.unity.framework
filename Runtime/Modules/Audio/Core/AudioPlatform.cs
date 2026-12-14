using System;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 音频模块对平台与引擎版本的全部依赖：编译期能力、时钟、浏览器出声检测、移动端输出开关。
    /// 平台相关的 <c>#if</c> 集中在这里（流后端除外）。每个服务持有一个实例，测试通过继承控制时间与平台行为。
    /// </summary>
    internal class AudioPlatform
    {
#if UNITY_WEBGL
        // Web 不支持 OnAudioFilterRead 和 Scriptable Audio Pipeline，Mixer 只能调音量，资源系统不允许同步加载。
        internal const bool Streams = false;
        internal const bool LowPassOcclusion = false;
        internal const bool SyncLoad = false;
        internal const AudioStreamBackend StreamBackend = AudioStreamBackend.None;
#else
        internal const bool Streams = true;
        internal const bool LowPassOcclusion = true;
        internal const bool SyncLoad = true;
#if ALICIZAX_AUDIO_GENERATOR && !ALICIZAX_AUDIO_FORCE_FILTER
        internal const AudioStreamBackend StreamBackend = AudioStreamBackend.Generator;
#else
        internal const AudioStreamBackend StreamBackend = AudioStreamBackend.Filter;
#endif
#endif

        // Web 上的 AudioRandomContainer 未经验证，暂不开放。
#if ALICIZAX_AUDIO_RESOURCE && !UNITY_WEBGL
        internal const bool Resources = true;

        internal static void AssignResource(AudioSource source, Object resource) => source.resource = (AudioResource)resource;
#else
        internal const bool Resources = false;

        internal static void AssignResource(AudioSource source, Object resource) => throw new PlatformNotSupportedException();
#endif

#if UNITY_WEBGL && !UNITY_EDITOR
        private const bool WebOutputGate = true;
#else
        private const bool WebOutputGate = false;
#endif

#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
        private const bool NativeMobileOutput = true;
#else
        private const bool NativeMobileOutput = false;
#endif

        /// <summary>dspTime 按 DSP 缓冲推进，帧率高时不是每帧都变；在这段时间内前进过就认为输出在运行。</summary>
        internal const float OutputStallSeconds = 0.25f;

        private double _lastDsp = double.NaN;
        private float _lastDspAdvance = float.NegativeInfinity;

        /// <summary>编译期能力，也是能力注入的上限。</summary>
        internal static AudioCapabilities CompiledCapabilities => new AudioCapabilities(Streams, StreamBackend, LowPassOcclusion, SyncLoad, Resources);

        /// <summary>音频内容时钟，暂停或挂起时停走。</summary>
        internal virtual double DspTime => AudioSettings.dspTime;

        /// <summary>交互时钟：淡变、遮挡检测间隔、缓存过期都用它。</summary>
        internal virtual float RealtimeSinceStartup => Time.realtimeSinceStartup;

        internal virtual float UnscaledDeltaTime => Time.unscaledDeltaTime;

        internal virtual int OutputSampleRate => AudioSettings.outputSampleRate;

        /// <summary>浏览器在用户交互之前不出声，需要出声门控。</summary>
        internal virtual bool GatesOutput => WebOutputGate;

        /// <summary>能否开关移动端的音频输出线程。</summary>
        internal virtual bool HasMobileOutput => NativeMobileOutput;

        /// <summary>音频输出是否在运行，以 dspTime 是否前进为准。每帧调用一次。</summary>
        internal virtual bool IsOutputRunning()
        {
            double dsp = DspTime;
            float now = RealtimeSinceStartup;
            if (!double.IsNaN(_lastDsp) && dsp > _lastDsp)
            {
                _lastDspAdvance = now;
            }

            _lastDsp = dsp;
            return now - _lastDspAdvance <= OutputStallSeconds;
        }

        internal virtual void StopMobileOutput()
        {
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            AudioSettings.Mobile.StopAudioOutput();
#endif
        }

        internal virtual void StartMobileOutput()
        {
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            AudioSettings.Mobile.StartAudioOutput();
#endif
        }
    }
}
