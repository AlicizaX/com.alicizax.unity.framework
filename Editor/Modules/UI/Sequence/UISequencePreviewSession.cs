using System;
using System.Collections.Generic;
using System.Globalization;
using AlicizaX.UI.Runtime;
using UnityEditor;
using UnityEngine;

namespace AlicizaX.UI.Editor
{
    internal sealed class UISequencePreviewSession : IDisposable
    {
        private readonly UISequenceTimeline _timeline = new();
        private readonly List<PropertyModification> _modifications = new();
        private AnimationModeDriver _driver;

        internal bool IsActive => _driver != null && AnimationMode.InAnimationMode(_driver);

        internal bool Begin(IReadOnlyList<UISequenceClip> clips, bool reversed = false)
        {
            if (IsActive) return true;
            if (EditorApplication.isPlayingOrWillChangePlaymode || AnimationMode.InAnimationMode()) return false;

            _timeline.Prepare(clips, reversed: reversed);
            _modifications.Clear();
            foreach (UISequenceTimeline.Track track in _timeline.Tracks)
            {
                if (EditorUtility.IsPersistent(track.Target)) return false;
                using var target = new SerializedObject(track.Target);
                foreach (string path in track.ChannelAction.PreviewPropertyPaths)
                {
                    using SerializedProperty property = target.FindProperty(path);
                    if (property == null || property.propertyType != SerializedPropertyType.Float) return false;
                    _modifications.Add(new PropertyModification
                    {
                        target = track.Target,
                        propertyPath = path,
                        value = property.floatValue.ToString("R", CultureInfo.InvariantCulture),
                    });
                }
            }

            if (_driver == null)
            {
                _driver = ScriptableObject.CreateInstance<AnimationModeDriver>();
                _driver.name = "UI Sequence Preview";
                _driver.hideFlags = HideFlags.HideAndDontSave;
            }
            AnimationMode.StartAnimationMode(_driver);
            foreach (PropertyModification modification in _modifications)
            {
                var binding = EditorCurveBinding.FloatCurve(string.Empty, modification.target.GetType(), modification.propertyPath);
                AnimationMode.AddPropertyModification(binding, modification, true);
            }
            return true;
        }

        internal void Sample(float time)
        {
            _timeline.Sample(time);
            EditorApplication.QueuePlayerLoopUpdate();
            SceneView.RepaintAll();
        }

        internal void Stop()
        {
            if (!IsActive) return;
            AnimationMode.StopAnimationMode(_driver);
            SceneView.RepaintAll();
        }

        public void Dispose()
        {
            Stop();
            if (_driver != null) UnityEngine.Object.DestroyImmediate(_driver);
        }
    }
}
