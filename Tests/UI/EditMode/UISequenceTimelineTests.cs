using System;
using System.Collections.Generic;
using System.Reflection;
using AlicizaX.UI.Runtime;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AlicizaX.UI.Tests
{
    public sealed class UISequenceTimelineTests
    {
        private GameObject _node;
        private UISequenceTimeline _timeline;

        [SetUp]
        public void SetUp()
        {
            _node = new GameObject("Sequence target", typeof(RectTransform));
            _timeline = new UISequenceTimeline();
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_node);

        private UISequenceClip Move(float start, float duration, float from, float to, bool previous = false) => new()
        {
            start = start,
            duration = duration,
            target = _node.transform,
            ease = UITransitionEase.Linear,
            action = new UISequenceAnchoredPositionAction
            {
                fromMode = previous ? UISequenceStartValue.Previous : UISequenceStartValue.Value,
                fromValue = new Vector4(from, 0f, 0f, 0f),
                toMode = UISequenceEndValue.Value,
                toValue = new Vector4(to, 0f, 0f, 0f),
            },
        };

        [Test]
        public void HoldsFirstValueAndGapsAndCanSeekBackward()
        {
            var rect = (RectTransform)_node.transform;
            rect.anchoredPosition = new Vector2(20f, 5f);
            _timeline.Prepare(new[] { Move(1f, 1f, 0f, 0f, true), Move(0.2f, 0.4f, 60f, 10f) });

            _timeline.Sample(0f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(80f));
            _timeline.Sample(0.8f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(30f));
            _timeline.Sample(1.5f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(25f));
            _timeline.Sample(0.4f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(55f).Within(0.001f));
        }

        [Test]
        public void CachedLayoutUsesTheCurrentBaselineAndRebuildsAfterAnEdit()
        {
            var rect = (RectTransform)_node.transform;
            var clip = Move(0f, 1f, 20f, 0f);
            UISequenceClip[] clips = { clip };
            var layout = new UISequenceTimeline.Layout();
            layout.Update(clips, 0);
            rect.anchoredPosition = new Vector2(10f, 0f);
            _timeline.Prepare(layout, opening: true, interrupted: false);
            _timeline.Sample(0f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(30f));

            rect.anchoredPosition = new Vector2(40f, 0f);
            layout.Update(clips, 0);
            _timeline.Prepare(layout, opening: true, interrupted: false);
            _timeline.Sample(0f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(60f));

            clip.start = 1f;
            layout.Update(clips, 1);
            _timeline.Prepare(layout, opening: true, interrupted: false);
            Assert.That(_timeline.Duration, Is.EqualTo(2f));
        }

        [Test]
        public void GraphicColorAndFadeUseOneTrackAndRejectOverlap()
        {
            var image = _node.AddComponent<Image>();
            var color = new UISequenceClip
            {
                target = image,
                duration = 0.5f,
                action = new UISequenceGraphicColorAction { toMode = UISequenceEndValue.Value, toValue = Color.red },
            };
            var fade = new UISequenceClip
            {
                target = image,
                start = 0.4f,
                action = new UISequenceGraphicAlphaAction
                {
                    fromMode = UISequenceStartValue.Previous,
                    toMode = UISequenceEndValue.Value,
                },
            };
            var issues = new List<UISequenceTimeline.Issue>();
            var clips = new[] { color, fade };
            _timeline.Prepare(clips, issues: issues);
            Assert.That(issues.Count, Is.EqualTo(1));
            Assert.That(issues[0].Index, Is.EqualTo(1));
            Assert.That(_timeline.Duration, Is.EqualTo(0.5f));

            fade.start = 0.5f;
            _timeline.Prepare(clips);
            _timeline.Sample(_timeline.Duration);
            Assert.That(_timeline.Tracks.Count, Is.EqualTo(1));
            Assert.That(image.color, Is.EqualTo(new Color(1f, 0f, 0f, 0f)));

            image.color = new Color(0f, 1f, 0f, 0f);
            _timeline.Sample(0.6f);
            Assert.That(image.color.g, Is.EqualTo(1f));
            _timeline.Sample(0.25f);
            _timeline.Sample(_timeline.Duration);
            Assert.That(image.color, Is.EqualTo(new Color(1f, 0f, 0f, 0f)));
        }

        [Test]
        public void GraphicFadeLeavesExternalRgbChangesInPlaceWhenRestoringAlpha()
        {
            var image = _node.AddComponent<Image>();
            image.color = new Color(1f, 0f, 0f, 0.8f);
            var clip = new UISequenceClip
            {
                target = image,
                ease = UITransitionEase.Linear,
                action = new UISequenceGraphicAlphaAction { toMode = UISequenceEndValue.Value },
            };
            _timeline.Prepare(new[] { clip });
            _timeline.Sample(clip.duration * 0.5f);
            image.color = new Color(0f, 1f, 0f, image.color.a);
            _timeline.Sample(clip.duration);
            Assert.That(image.color, Is.EqualTo(new Color(0f, 1f, 0f, 0f)));

            _timeline.Remember(false);
            _timeline.Prepare(Array.Empty<UISequenceClip>(), opening: true);
            _timeline.Sample(0f);
            Assert.That(image.color, Is.EqualTo(new Color(0f, 1f, 0f, 0.8f)));
        }

        [Test]
        public void SamplingAndPreparingReusedBuffersAreAllocationFree()
        {
            UISequenceClip[] clips = { Move(0f, 0.5f, 60f, 10f), Move(0.5f, 0.5f, 0f, 0f, true) };
            for (int i = 0; i < 4; i++) SamplePass(clips);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 32; i++) SamplePass(clips);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(allocated, Is.Zero);
        }

        private void SamplePass(UISequenceClip[] clips)
        {
            _timeline.Prepare(clips, opening: true);
            for (int frame = 0; frame < 120; frame++) _timeline.Sample(frame / 119f);
            _timeline.Remember(true);
        }

        [Test]
        public void PreviewRestorePreservesPrefabOverrides()
        {
            using var preview = (IDisposable)Activator.CreateInstance(EditorType("UISequencePreviewSession"), true);
            Type type = preview.GetType();
            string path = $"Assets/__SequencePreview_{Guid.NewGuid():N}.prefab";
            GameObject instance = null;
            try
            {
                _node.AddComponent<CanvasGroup>().alpha = 0.8f;
                GameObject prefab = PrefabUtility.SaveAsPrefabAsset(_node, path);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                var rect = (RectTransform)instance.transform;
                var group = instance.GetComponent<CanvasGroup>();
                using (var serialized = new SerializedObject(rect))
                {
                    serialized.FindProperty("m_AnchoredPosition").vector2Value = new Vector2(13f, 4f);
                    serialized.ApplyModifiedProperties();
                }

                PropertyModification[] before = PrefabUtility.GetPropertyModifications(instance);
                UISequenceClip position = Move(0f, 1f, 30f, 0f);
                position.target = rect;
                UISequenceClip opacity = new()
                {
                    target = group,
                    action = new UISequenceCanvasGroupAlphaAction { fromMode = UISequenceStartValue.Value },
                };
                Assert.That(Invoke(type, preview, "Begin", new object[] { new[] { position, opacity }, false }), Is.True);
                Invoke(type, preview, "Sample", new object[] { 0f });
                Assert.That(rect.anchoredPosition.x, Is.EqualTo(43f));
                Assert.That(group.alpha, Is.Zero);

                Invoke(type, preview, "Stop", Array.Empty<object>());
                Assert.That(rect.anchoredPosition, Is.EqualTo(new Vector2(13f, 4f)));
                Assert.That(group.alpha, Is.EqualTo(0.8f));
                PropertyModification[] after = PrefabUtility.GetPropertyModifications(instance);
                Assert.That(Array.ConvertAll(after, DescribeOverride), Is.EquivalentTo(Array.ConvertAll(before, DescribeOverride)));
            }
            finally
            {
                Object.DestroyImmediate(instance);
                AssetDatabase.DeleteAsset(path);
            }
        }

        private static string DescribeOverride(PropertyModification modification) =>
            $"{modification.propertyPath}={modification.value}";

        [Test]
        public void InspectorPersistsAndDuplicatesAnIndependentCallback()
        {
            var transition = _node.AddComponent<UISequenceTransition>();
            UnityEditor.Editor editor = UnityEditor.Editor.CreateEditor(transition);
            try
            {
                editor.CreateInspectorGUI();
                Type type = editor.GetType();
                Invoke(type, editor, "AddClip", Array.Empty<object>());
                var authored = new UISequenceCallbackAction();
                UnityEventTools.AddBoolPersistentListener(authored.callback, _node.SetActive, true);
                Invoke(type, editor, "SetAction", new object[] { 0, authored, null });

                UISequenceClip clip = transition.GetClips(true)[0];
                var action = (UISequenceCallbackAction)clip.action;
                Assert.That(clip.target, Is.Null);
                Assert.That(action.callback.GetPersistentEventCount(), Is.EqualTo(1));
                Assert.That(action.callback.GetPersistentTarget(0), Is.SameAs(_node));

                Invoke(type, editor, "DuplicateClip", Array.Empty<object>());
                var duplicate = (UISequenceCallbackAction)transition.GetClips(true)[1].action;
                Assert.That(duplicate, Is.Not.SameAs(action));
                Assert.That(duplicate.callback.GetPersistentTarget(0), Is.SameAs(_node));
                Assert.That(duplicate.callback.GetPersistentMethodName(0), Is.EqualTo(nameof(GameObject.SetActive)));
            }
            finally
            {
                Object.DestroyImmediate(editor);
            }
        }

        [Test]
        public void ManualButtonDoesNotClaimTheHolderTransition()
        {
            var holder = _node.AddComponent<UIWindowHolder>();
            var button = new GameObject("Button", typeof(RectTransform), typeof(Button), typeof(UISequenceTransition));
            button.transform.SetParent(_node.transform, false);
            var sequence = button.GetComponent<UISequenceTransition>();
            Type binder = EditorType("UIHolderTransitionBinder");
            Invoke(binder, null, "Refresh", new object[] { holder });
            Assert.That(holder.UITransition, Is.Null);

            using var serialized = new SerializedObject(sequence);
            serialized.FindProperty("bindingMode").enumValueIndex = (int)UISequenceBindingMode.FollowHolder;
            serialized.ApplyModifiedProperties();
            Invoke(binder, null, "Refresh", new object[] { holder });
            Assert.That(holder.UITransition, Is.SameAs(sequence));
        }

        [Test]
        public void BuiltInEasesHitBothEndsExactlyAndAreContinuous()
        {
            foreach (UITransitionEase ease in Enum.GetValues(typeof(UITransitionEase)))
            {
                if (ease == UITransitionEase.Custom) continue;
                string name = ease.ToString();
                Assert.That(UITransitionEasing.Evaluate(ease, 0f), Is.EqualTo(0f), name);
                Assert.That(UITransitionEasing.Evaluate(ease, 1f), Is.EqualTo(1f), name);
                Assert.That(UITransitionEasing.Evaluate(ease, 1e-4f), Is.EqualTo(0f).Within(0.01f), name);
                Assert.That(UITransitionEasing.Evaluate(ease, 1f - 1e-4f), Is.EqualTo(1f).Within(0.01f), name);
                Assert.That(UITransitionEasing.Evaluate(ease, 0.5f - 1e-5f),
                    Is.EqualTo(UITransitionEasing.Evaluate(ease, 0.5f + 1e-5f)).Within(0.001f), name);
            }

            Assert.That(UITransitionEasing.Evaluate(UITransitionEase.InOutQuad, 0.25f), Is.EqualTo(0.125f));
            Assert.That(UITransitionEasing.Evaluate(UITransitionEase.InOutSine, 0.5f), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(UITransitionEasing.Evaluate(UITransitionEase.InBack, 0.3f), Is.LessThan(0f));
            Assert.That(UITransitionEasing.Evaluate(UITransitionEase.OutElastic, 0.1f), Is.GreaterThan(1f));
        }

        [Test]
        public void CustomCurveCanOvershootAndSettleBackOnTheStartValue()
        {
            var rect = (RectTransform)_node.transform;
            rect.anchoredPosition = new Vector2(20f, 0f);
            UISequenceClip punch = Move(0f, 1f, 0f, 100f);
            punch.ease = UITransitionEase.Custom;
            punch.curve = new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(0.5f, 1f), new Keyframe(1f, 0f));
            UISequenceClip follow = Move(1f, 1f, 0f, 50f, previous: true);
            _timeline.Prepare(new[] { punch, follow });

            _timeline.Sample(0.5f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(120f).Within(0.001f));
            _timeline.Sample(0.75f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(20f + 100f * punch.curve.Evaluate(0.75f)).Within(0.001f));
            _timeline.Sample(1f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(20f).Within(0.001f));
            _timeline.Sample(1.5f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(45f).Within(0.001f));
        }

        [Test]
        public void EmptyCustomCurveIsReportedAndPlaysLinearly()
        {
            var rect = (RectTransform)_node.transform;
            UISequenceClip clip = Move(0f, 1f, 0f, 100f);
            clip.ease = UITransitionEase.Custom;
            clip.curve = new AnimationCurve();
            var issues = new List<UISequenceTimeline.Issue>();
            _timeline.Prepare(new[] { clip }, issues: issues);

            Assert.That(issues.Count, Is.EqualTo(1));
            _timeline.Sample(0.25f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(25f).Within(0.001f));
        }

        [Test]
        public void RotationTurnsPastHalfACircle()
        {
            Transform transform = _node.transform;
            transform.localRotation = Quaternion.Euler(0f, 0f, 30f);
            _timeline.Prepare(new[] { Rotate(UISequenceStartValue.Value, -360f, UISequenceEndValue.Original, 0f) }, opening: true);

            _timeline.Sample(0.25f);
            AssertRotation(transform, 30f - 270f);
            _timeline.Sample(0.5f);
            AssertRotation(transform, 30f - 180f);
            _timeline.Sample(1f);
            AssertRotation(transform, 30f);
        }

        [Test]
        public void RotationRecognizesItsOwnWriteAcrossEquivalentAngles()
        {
            Transform transform = _node.transform;
            transform.localRotation = Quaternion.Euler(0f, 0f, 30f);
            _timeline.Prepare(new[] { Rotate(UISequenceStartValue.Original, 0f, UISequenceEndValue.Value, -450f) });
            _timeline.Sample(1f);
            AssertRotation(transform, -420f);
            _timeline.Remember(false);

            _timeline.Prepare(new[] { Rotate(UISequenceStartValue.Value, 90f, UISequenceEndValue.Original, 0f) }, opening: true);
            _timeline.Sample(0f);
            AssertRotation(transform, 120f);
            _timeline.Sample(1f);
            AssertRotation(transform, 30f);
        }

        [Test]
        public void ReversedTimelineReplaysTheOpenPathBackwards()
        {
            var rect = (RectTransform)_node.transform;
            UISequenceClip first = Move(0f, 0.2f, 100f, 50f);
            first.ease = UITransitionEase.OutQuad;
            UISequenceClip second = Move(0.2f, 0.3f, 0f, 0f, previous: true);
            second.ease = UITransitionEase.InCubic;
            UISequenceClip[] clips = { second, first };
            float[] times = { 0f, 0.05f, 0.2f, 0.33f, 0.5f };
            var expected = new float[times.Length];
            for (int i = 0; i < times.Length; i++)
            {
                rect.anchoredPosition = new Vector2(20f, 0f);
                _timeline.Prepare(clips, opening: true);
                _timeline.Sample(0.5f - times[i]);
                expected[i] = rect.anchoredPosition.x;
            }

            var reversed = new UISequenceTimeline();
            rect.anchoredPosition = new Vector2(20f, 0f);
            reversed.Prepare(clips, reversed: true);
            Assert.That(reversed.Duration, Is.EqualTo(0.5f));
            for (int i = 0; i < times.Length; i++)
            {
                reversed.Sample(times[i]);
                Assert.That(rect.anchoredPosition.x, Is.EqualTo(expected[i]).Within(0.001f), $"t={times[i]}");
            }
        }

        [Test]
        public void InterruptedReverseStartsFromTheCurrentValue()
        {
            var rect = (RectTransform)_node.transform;
            rect.anchoredPosition = new Vector2(20f, 0f);
            UISequenceClip[] clips = { Move(0f, 0.2f, 100f, 50f), Move(0.2f, 0.2f, 0f, 0f, previous: true) };
            _timeline.Prepare(clips, opening: true);
            _timeline.Sample(0.3f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(45f).Within(0.001f));
            _timeline.Remember(true);

            _timeline.Prepare(clips, interrupted: true, reversed: true);
            _timeline.Sample(0f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(45f).Within(0.001f));
            _timeline.Sample(0.1f);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(57.5f).Within(0.001f));
            _timeline.Sample(_timeline.Duration);
            Assert.That(rect.anchoredPosition.x, Is.EqualTo(120f));
        }

        private UISequenceClip Rotate(UISequenceStartValue fromMode, float from, UISequenceEndValue toMode, float to) => new()
        {
            duration = 1f,
            target = _node.transform,
            ease = UITransitionEase.Linear,
            action = new UISequenceRotationAction
            {
                fromMode = fromMode,
                fromValue = new Vector4(0f, 0f, from, 0f),
                toMode = toMode,
                toValue = new Vector4(0f, 0f, to, 0f),
            },
        };

        private static void AssertRotation(Transform transform, float z) =>
            Assert.That(Quaternion.Angle(transform.localRotation, Quaternion.Euler(0f, 0f, z)), Is.LessThan(0.01f), $"z={z}");

        private static Type EditorType(string name) => Type.GetType($"AlicizaX.UI.Editor.{name}, AlicizaX.Framework.Editor", true);

        private static object Invoke(Type type, object target, string method, object[] args) =>
            type.GetMethod(method, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic).Invoke(target, args);
    }
}
