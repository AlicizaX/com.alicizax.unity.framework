#if !UNITY_WEBGL && ALICIZAX_AUDIO_GENERATOR && !ALICIZAX_AUDIO_FORCE_FILTER
using System;
using System.Runtime.InteropServices;
using Unity.IntegerTime;
using UnityEngine;
using UnityEngine.Audio;
using static UnityEngine.Audio.ProcessorInstance;
// CreateInstance 的参数类型：6.3 ~ 6.6 为 ProcessorInstance.CreationParameters，6.7 起为 GeneratorInstance.CreationParameters
#if ALICIZAX_AUDIO_GENERATOR_6000_7
using GeneratorCreationParameters = UnityEngine.Audio.GeneratorInstance.CreationParameters;
#else
using GeneratorCreationParameters = UnityEngine.Audio.ProcessorInstance.CreationParameters;
#endif

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 托管 <see cref="IAudioStream"/> 专用的 <see cref="IAudioGenerator"/>（<c>isRealtime == false</c>）。
    /// 与 <see cref="AudioStreamPort"/>（环形缓冲直通，启用 Burst 时 <c>isRealtime == true</c>）拆分为独立的
    /// <see cref="UnityEngine.Object"/> 实例，确保同一流声源在环形缓冲与托管流之间切换复用时引擎刷新实时管线属性。
    /// 仅在首次挂接托管 <see cref="IAudioStream"/> 时懒创建，随端口销毁而释放。
    /// </summary>
    internal sealed class AudioStreamCallbackGenerator : ScriptableObject, IAudioGenerator
    {
        private AudioStreamHandoff _handoff;

        public bool isFinite => false;
        public bool isRealtime => false;
        public DiscreteTime? length => null;

        internal static AudioStreamCallbackGenerator Create(AudioStreamHandoff handoff)
        {
            AudioStreamCallbackGenerator generator = CreateInstance<AudioStreamCallbackGenerator>();
            generator.hideFlags = HideFlags.HideAndDontSave;
            generator._handoff = handoff;
            return generator;
        }

        public GeneratorInstance CreateInstance(ControlContext context, AudioFormat? nestedConfiguration, GeneratorCreationParameters creationParameters)
        {
            if (_handoff == null)
            {
                throw new InvalidOperationException("AudioStreamCallbackGenerator is not initialized.");
            }

            GCHandle gcHandle = GCHandle.Alloc(_handoff);
            try
            {
                IntPtr handle = GCHandle.ToIntPtr(gcHandle);
                int session = _handoff.ActiveSession;
                return context.AllocateGenerator(new CallbackRealtime { Handoff = handle, Session = session }, new CallbackControl { Handoff = handle },
                    nestedConfiguration, creationParameters);
            }
            catch
            {
                gcHandle.Free();
                throw;
            }
        }
    }
}
#endif
