using System;
using UnityEngine;

namespace AlicizaX.Audio.Runtime
{
    /// <summary>
    /// 把 <see cref="IAudioStream"/> 接到池化声源上。声源循环播放全 1 的载波，Unity 照常对它做混音、3D 衰减和声像，
    /// 这里再把流的样本乘上去，所以流拿到的处理和普通 clip 一样。
    /// 只有播过流的声源才会挂这个组件，并且排在遮挡低通前面，低通才作用得到流上。
    /// </summary>
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    internal sealed class AudioStreamFilter : MonoBehaviour
    {
        private readonly object _gate = new object();
        private IAudioStream _stream;
        private int _sampleRate;
        private float[] _samples = Array.Empty<float>();

        internal bool HasStream => _stream != null;

        internal void Attach(IAudioStream stream, int sampleRate)
        {
            // 主线程按 DSP 缓冲大小预分配，音频线程正常不再分配
            AudioSettings.GetDSPBufferSize(out int frames, out _);
            lock (_gate)
            {
                if (_samples.Length < frames)
                {
                    _samples = new float[frames];
                }

                _stream = stream;
                _sampleRate = sampleRate;
            }
        }

        internal void SetSampleRate(int sampleRate)
        {
            lock (_gate)
            {
                _sampleRate = sampleRate;
            }
        }

        /// <summary>和音频线程拿同一把锁，返回之后流不会再被读。</summary>
        internal void Detach()
        {
            lock (_gate)
            {
                _stream = null;
            }
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            lock (_gate)
            {
                if (_stream == null)
                {
                    return;
                }

                int frames = data.Length / channels;
                if (_samples.Length < frames)
                {
                    _samples = new float[frames];
                }

                Span<float> samples = _samples.AsSpan(0, frames);
                samples.Clear();
                _stream.Read(samples, _sampleRate);

                for (int frame = 0, i = 0; frame < frames; frame++)
                {
                    float sample = samples[frame];
                    for (int c = 0; c < channels; c++, i++)
                    {
                        data[i] *= sample;
                    }
                }
            }
        }
    }
}
