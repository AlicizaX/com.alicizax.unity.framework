using System.Threading;
using Unity.Scripting.LifecycleManagement;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 系统事件的静态路由：<c>AudioSettings.OnAudioConfigurationChanged</c> 与 <c>Application.lowMemory</c>
    /// 只订阅一次，转发给当前服务。
    /// 不重载域进入 Play 时静态状态会保留，因此在 <c>SubsystemRegistration</c> 中显式重置，订阅前先退订。
    /// </summary>
    [NoAutoStaticsCleanup]
    internal static class AudioSystemEvents
    {
        private static AudioService s_current;

        internal static AudioService Current => Volatile.Read(ref s_current);

        internal static void Attach(AudioService service)
        {
            Volatile.Write(ref s_current, service);
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
            Application.lowMemory -= OnLowMemory;
            Application.lowMemory += OnLowMemory;
        }

        internal static void Detach(AudioService service)
        {
            if (!ReferenceEquals(Volatile.Read(ref s_current), service))
            {
                return;
            }

            Unsubscribe();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOnEnterPlayMode()
        {
            Unsubscribe();
        }

        private static void Unsubscribe()
        {
            Volatile.Write(ref s_current, null);
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            Application.lowMemory -= OnLowMemory;
        }

        // 可能在音频线程上触发，只置标志，下一帧再恢复
        private static void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            Volatile.Read(ref s_current)?.OnAudioConfigurationChanged(deviceWasChanged);
        }

        private static void OnLowMemory()
        {
            Volatile.Read(ref s_current)?.OnLowMemory();
        }
    }
}
