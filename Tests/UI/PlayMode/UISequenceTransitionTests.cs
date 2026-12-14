#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using AlicizaX.UI.Runtime;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AlicizaX.UI.Tests
{
    public sealed class UISequenceTransitionTests
    {
        private GameObject _node;
        private UISequenceTransition _animation;

        [SetUp]
        public void SetUp()
        {
            _node = new GameObject("Sequence button", typeof(RectTransform), typeof(Button));
            _animation = _node.AddComponent<UISequenceTransition>();
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_node);

        [UnityTest]
        public IEnumerator StandaloneButtonPlaybackFiresMarkersInTimelineOrder()
        {
            var markers = new List<int>();
            _animation.GetClips(true).Add(Marker(0.03f, () => markers.Add(3)));
            _animation.GetClips(true).Add(Marker(0f, () => markers.Add(1)));
            _animation.GetClips(true).Add(Marker(0.03f, () => markers.Add(4)));
            _animation.GetClips(true).Add(Marker(0.01f, () => markers.Add(2)));
            _animation.GetClips(true).Add(Scale(0.04f, new Vector3(1.2f, 1.2f, 1.2f)));

            yield return _animation.Open(false).ToCoroutine();

            Assert.That(markers, Is.EqualTo(new[] { 1, 2, 3, 4 }));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(1.2f).Within(0.0001f));
            yield return _animation.Open(false).ToCoroutine();
            Assert.That(_node.transform.localScale.x, Is.EqualTo(1.2f).Within(0.0001f));
        }

        [Test]
        public void SnapFiresOnlyOptedInMarkersAndOpenRestoresCloseOnlyTracks()
        {
            var seen = new List<float>();
            _animation.GetClips(false).Add(Scale(0.2f, new Vector3(0.5f, 0.5f, 0.5f)));
            _animation.GetClips(false).Add(Marker(0f, () => Assert.Fail("Snap invoked an unselected callback")));
            _animation.GetClips(false).Add(Marker(0.1f, () => seen.Add(_node.transform.localScale.x), true));
            _animation.Close(true).GetAwaiter().GetResult();
            Assert.That(seen, Is.EqualTo(new[] { 0.5f }));

            _animation.Open(true).GetAwaiter().GetResult();
            Assert.That(_node.transform.localScale, Is.EqualTo(Vector3.one));
        }

        [UnityTest]
        public IEnumerator InterruptingFromACallbackKeepsTheNewPlaybackState()
        {
            var markers = new List<int>();
            _animation.GetClips(true).Add(Scale(0.2f, Vector3.one * 1.5f));
            _animation.GetClips(true).Add(Marker(0.02f, () =>
            {
                markers.Add(1);
                float current = _node.transform.localScale.x;
                _animation.PlayClose();
                Assert.That(_node.transform.localScale.x, Is.EqualTo(current));
            }));
            _animation.GetClips(true).Add(Marker(0.05f, () => markers.Add(2)));
            _animation.GetClips(false).Add(Scale(0.03f, Vector3.one * 0.8f));
            _animation.GetClips(false).Add(Marker(0.03f, () => markers.Add(3)));

            yield return _animation.Open(false).ToCoroutine();
            yield return UniTask.WaitUntil(() => markers.Contains(3))
                .Timeout(TimeSpan.FromSeconds(2)).ToCoroutine();

            Assert.That(markers, Is.EqualTo(new[] { 1, 3 }));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.8f).Within(0.0001f));
        }

        [UnityTest]
        public IEnumerator InterruptingOnTheInitialPropertyWriteKeepsTheNewClock()
        {
            var image = _node.AddComponent<Image>();
            _animation.GetClips(true).Add(new UISequenceClip
            {
                target = image,
                action = new UISequenceGraphicColorAction
                {
                    fromMode = UISequenceStartValue.Value,
                    fromValue = Color.red,
                },
            });
            _animation.GetClips(true).Add(Marker(0f, () => Assert.Fail("The interrupted timeline invoked a callback")));
            _animation.GetClips(false).Add(Scale(0.03f, Vector3.one * 0.8f));
            bool finished = false;
            _animation.GetClips(false).Add(Marker(0.03f, () => finished = true));

            void PlayClose()
            {
                image.UnregisterDirtyVerticesCallback(PlayClose);
                _animation.PlayClose();
            }

            image.RegisterDirtyVerticesCallback(PlayClose);
            Assert.That(_animation.Open(false).Status, Is.EqualTo(UniTaskStatus.Succeeded));
            yield return UniTask.WaitUntil(() => finished).Timeout(TimeSpan.FromSeconds(2)).ToCoroutine();

            Assert.That(image.color, Is.EqualTo(Color.red));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.8f).Within(0.0001f));
        }

        [UnityTest]
        public IEnumerator HolderPlaybackSamplesSegmentsAtExactMarkerTimes()
        {
            using var fixture = new UIFixture();
            UIProbeWindow window = fixture.Open();
            window.Holder.SetTransition(_animation);
            var scales = new List<float>();
            List<UISequenceClip> clips = _animation.GetClips(false);
            clips.Add(Scale(0.04f, Vector3.one * 0.8f));
            UISequenceClip second = Scale(0.04f, Vector3.one * 0.6f);
            second.start = 0.06f;
            ((UISequenceScaleAction)second.action).fromMode = UISequenceStartValue.Previous;
            clips.Add(second);
            clips.Add(Marker(0.02f, () => scales.Add(_node.transform.localScale.x)));
            clips.Add(Marker(0.05f, () => scales.Add(_node.transform.localScale.x)));
            clips.Add(Marker(0.08f, () => scales.Add(_node.transform.localScale.x)));

            UniTask close = fixture.Service.CloseUI<UIProbeWindow>().AwaitTransition();
            Assert.That(window.State, Is.EqualTo(UIState.Closing));
            yield return fixture.Wait(close);

            Assert.That(window.State, Is.EqualTo(UIState.Closed));
            Assert.That(scales, Is.EqualTo(new[] { 0.9f, 0.8f, 0.7f }).Within(0.0001f));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.6f).Within(0.0001f));
        }

        [UnityTest]
        public IEnumerator StaggeredPlaybackCanBeInterruptedDuringAWrite()
        {
            var image = _node.AddComponent<Image>();
            List<UISequenceClip> openClips = _animation.GetClips(true);
            openClips.Add(Recolor(0f, 0.2f, Color.red));
            openClips.Add(Recolor(0.2f, 0.1f, Color.green));
            openClips.Add(Scale(0.2f, Vector3.one * 1.5f));
            List<UISequenceClip> closeClips = _animation.GetClips(false);
            closeClips.Add(Recolor(0f, 0.04f, Color.blue));
            closeClips.Add(Scale(0.04f, Vector3.one * 0.8f));

            UniTask open = _animation.Open(false);
            UniTask close = default;
            bool interrupted = false;
            image.RegisterDirtyVerticesCallback(Interrupt);
            yield return open.ToCoroutine();
            Assert.That(interrupted, Is.True);
            yield return close.ToCoroutine();
            Assert.That(image.color, Is.EqualTo(Color.blue));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.8f).Within(0.0001f));

            UISequenceClip Recolor(float start, float duration, Color color) => new()
            {
                target = image,
                start = start,
                duration = duration,
                ease = UITransitionEase.Linear,
                action = new UISequenceGraphicColorAction
                {
                    fromMode = UISequenceStartValue.Previous,
                    toMode = UISequenceEndValue.Value,
                    toValue = color,
                },
            };

            void Interrupt()
            {
                image.UnregisterDirtyVerticesCallback(Interrupt);
                Color current = image.color;
                interrupted = true;
                close = _animation.Close(false);
                Assert.That(image.color, Is.EqualTo(current));
            }
        }

        [UnityTest]
        public IEnumerator PlaybackCanUseUnscaledTime()
        {
            _animation.GetClips(true).Add(Scale(0.04f, Vector3.one * 1.2f));
            float previousScale = Time.timeScale;
            try
            {
                Time.timeScale = 0f;
                yield return _animation.Open(false).Timeout(TimeSpan.FromSeconds(2), DelayType.Realtime).ToCoroutine();
                Assert.That(_node.transform.localScale.x, Is.EqualTo(1.2f).Within(0.0001f));
            }
            finally
            {
                Time.timeScale = previousScale;
            }
        }

        [UnityTest]
        public IEnumerator InterruptingOneSimultaneousPlaybackLeavesTheOthersPlaying()
        {
            var sibling = new GameObject("Sequence sibling", typeof(UISequenceTransition));
            try
            {
                var siblingAnimation = sibling.GetComponent<UISequenceTransition>();
                UISequenceClip siblingScale = Scale(0.08f, Vector3.one * 1.4f);
                siblingScale.target = sibling.transform;
                siblingAnimation.GetClips(true).Add(siblingScale);
                float siblingMarkerScale = 0f;
                siblingAnimation.GetClips(true).Add(Marker(0.02f, () => siblingMarkerScale = sibling.transform.localScale.x));

                _animation.GetClips(false).Add(Scale(0.04f, Vector3.one * 0.7f));
                _animation.GetClips(true).Add(Scale(0.08f, Vector3.one * 1.4f));
                _animation.GetClips(true).Add(Marker(0.02f, () => _animation.Close(true).GetAwaiter().GetResult()));
                _animation.GetClips(true).Add(Marker(0.04f, () => Assert.Fail("An interrupted batch member invoked a callback.")));

                UniTask first = _animation.Open(false);
                UniTask second = siblingAnimation.Open(false);
                yield return first.ToCoroutine();
                yield return second.ToCoroutine();

                Assert.That(_node.transform.localScale.x, Is.EqualTo(0.7f).Within(0.0001f));
                Assert.That(siblingMarkerScale, Is.EqualTo(1.1f).Within(0.0001f));
                Assert.That(sibling.transform.localScale.x, Is.EqualTo(1.4f).Within(0.0001f));
            }
            finally
            {
                Object.DestroyImmediate(sibling);
            }
        }

        [UnityTest]
        public IEnumerator CloseCanReplayTheOpenTimelineBackwards()
        {
            var group = _node.AddComponent<CanvasGroup>();
            AddReversibleOpen(group, 0.06f);
            _animation.GetClips(false).Add(Marker(0f, () => Assert.Fail("Close clips must be ignored when reversing.")));
            SetCloseReversesOpen(true);

            yield return _animation.Open(false).ToCoroutine();
            Assert.That(group.alpha, Is.EqualTo(1f));
            Assert.That(_node.transform.localScale, Is.EqualTo(Vector3.one));

            yield return _animation.Close(false).ToCoroutine();
            Assert.That(group.alpha, Is.EqualTo(0f));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.5f).Within(0.0001f));

            yield return _animation.Open(false).ToCoroutine();
            Assert.That(group.alpha, Is.EqualTo(1f));
            Assert.That(_node.transform.localScale, Is.EqualTo(Vector3.one));
        }

        [UnityTest]
        public IEnumerator ReversedCloseInterruptingOpenContinuesFromTheCurrentPose()
        {
            var group = _node.AddComponent<CanvasGroup>();
            AddReversibleOpen(group, 1f);
            SetCloseReversesOpen(true);

            UniTask open = _animation.Open(false);
            yield return UniTask.WaitUntil(() => group.alpha > 0.05f).Timeout(TimeSpan.FromSeconds(2)).ToCoroutine();
            float alpha = group.alpha;
            float scale = _node.transform.localScale.x;
            Assert.That(alpha, Is.LessThan(1f));

            UniTask close = _animation.Close(false);
            Assert.That(group.alpha, Is.EqualTo(alpha));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(scale));
            yield return open.ToCoroutine();
            yield return close.ToCoroutine();
            Assert.That(group.alpha, Is.EqualTo(0f));
            Assert.That(_node.transform.localScale.x, Is.EqualTo(0.5f).Within(0.0001f));
        }

        private void AddReversibleOpen(CanvasGroup group, float duration)
        {
            _animation.GetClips(true).Add(new UISequenceClip
            {
                target = group,
                duration = duration,
                ease = UITransitionEase.OutCubic,
                action = new UISequenceCanvasGroupAlphaAction
                {
                    fromMode = UISequenceStartValue.Value,
                    toMode = UISequenceEndValue.Original,
                },
            });
            _animation.GetClips(true).Add(new UISequenceClip
            {
                target = _node.transform,
                duration = duration,
                ease = UITransitionEase.OutCubic,
                action = new UISequenceScaleAction
                {
                    fromMode = UISequenceStartValue.Value,
                    fromValue = new Vector4(0.5f, 0.5f, 0.5f, 0f),
                    toMode = UISequenceEndValue.Original,
                },
            });
        }

        private void SetCloseReversesOpen(bool value) =>
            typeof(UISequenceTransition)
                .GetField("closeReversesOpen", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(_animation, value);

        private UISequenceClip Scale(float duration, Vector3 to) => new()
        {
            target = _node.transform,
            duration = duration,
            ease = UITransitionEase.Linear,
            action = new UISequenceScaleAction
            {
                toMode = UISequenceEndValue.Value,
                toValue = to,
            },
        };

        private static UISequenceClip Marker(float time, UnityEngine.Events.UnityAction callback, bool snap = false)
        {
            var action = new UISequenceCallbackAction { invokeOnSnap = snap };
            action.callback.AddListener(callback);
            return new UISequenceClip { start = time, action = action };
        }
    }
}
#endif
