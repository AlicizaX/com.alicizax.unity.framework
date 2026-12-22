#if UNITY_WEBGL
using System;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// WebGL 不支持 OnAudioFilterRead 和 Scriptable Audio Pipeline，流后端不参与编译。
    /// TryPlay 已返回 <see cref="AudioPlayError.StreamsNotSupported"/>，走到这里说明框架有缺陷，直接抛出异常。
    /// </summary>
    internal sealed unsafe partial class AudioStreamPort
    {
        internal const AudioStreamBackend Backend = AudioStreamBackend.None;
        internal const bool RealtimeBurst = false;

        internal static AudioStreamPort Create(AudioSource source, AudioClip carrier, AudioPlatform platform) => throw new PlatformNotSupportedException();

        internal bool HasReadEnded(IntPtr token, int seq) => throw new PlatformNotSupportedException();

        internal static void ReleaseDetachToken(IntPtr token)
        {
        }

        internal void OnAudioReset(int outputSampleRate, AudioClip carrier) => throw new PlatformNotSupportedException();

        internal void RebindCarrier(AudioClip carrier) => throw new PlatformNotSupportedException();

        private void AttachBackend(AudioRingHeader* ring) => throw new PlatformNotSupportedException();

        private void AttachBackend(IAudioStream reader) => throw new PlatformNotSupportedException();

        private bool DetachBackend(out IntPtr releaseToken, out int seq) => throw new PlatformNotSupportedException();

        private bool HasReaderEnded(IAudioStream reader) => throw new PlatformNotSupportedException();

        private void ReleaseBackend()
        {
        }
    }
}
#endif
