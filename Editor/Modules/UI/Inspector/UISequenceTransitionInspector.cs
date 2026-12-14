using System.Collections.Generic;
using AlicizaX.Editor.UIToolkit;
using AlicizaX.UI.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace AlicizaX.UI.Editor
{
    [CustomEditor(typeof(UISequenceTransition))]
    internal sealed class UISequenceTransitionInspector : AlicizaUIEditor
    {
        private const string PlayTooltip = "Preview the selected timeline from the playhead.";
        private static readonly string[] FromOptions = { "Original", "Value", "Previous clip" };
        private static readonly string[] ToOptions = { "Original", "Value" };
        private const string ReverseTooltip =
            "Close plays the Open timeline backwards; close clips are ignored. Callback clips are not mirrored.";

        private static readonly UITransitionEase[] Eases =
        {
            UITransitionEase.Linear,
            UITransitionEase.InQuad, UITransitionEase.OutQuad, UITransitionEase.InOutQuad,
            UITransitionEase.InCubic, UITransitionEase.OutCubic, UITransitionEase.InOutCubic,
            UITransitionEase.InSine, UITransitionEase.OutSine, UITransitionEase.InOutSine,
            UITransitionEase.InBack, UITransitionEase.OutBack, UITransitionEase.InOutBack,
            UITransitionEase.OutElastic, UITransitionEase.OutBounce,
            UITransitionEase.Custom,
        };

        private static readonly string[] EaseNames =
        {
            "Linear",
            "In Quad", "Out Quad", "In Out Quad",
            "In Cubic", "Out Cubic", "In Out Cubic",
            "In Sine", "Out Sine", "In Out Sine",
            "In Back", "Out Back", "In Out Back",
            "Out Elastic", "Out Bounce",
            "Custom Curve",
        };

        private readonly List<UISequenceClip> _mirror = new();
        private readonly UISequenceTimeline _validation = new();
        private readonly List<UISequenceTimeline.Issue> _issues = new();
        private UISequenceTransition _transition;
        private UISequencePreviewSession _preview;
        private UISequenceTimelineView _timeline;
        private SerializedProperty _openClips;
        private SerializedProperty _closeClips;
        private SerializedProperty _closeReversesOpen;
        private VisualElement _details;
        private AlicizaRow _reverseRow;
        private AlicizaPillToggle _reverseToggle;
        private Button _addClip;
        private Label _timeLabel;
        private Label _issueLabel;
        private Label _previewHint;
        private Button _openButton;
        private Button _closeButton;
        private Button _playButton;
        private int _selected = -1;
        private bool _opening = true;
        private bool _playing;
        private float _cursor;
        private float _playFrom;
        private double _playStartedAt;

        /// <summary>关闭倒放打开：Close 页展示并预览镜像后的打开片段，只读。</summary>
        private bool Reversed => !_opening && _transition.CloseReversesOpen;
        private SerializedProperty Clips => _opening || Reversed ? _openClips : _closeClips;
        private List<UISequenceClip> ClipData => _transition.GetClips(_opening || Reversed);

        private void OnEnable()
        {
            _transition = (UISequenceTransition)target;
            _openClips = Find("openClips");
            _closeClips = Find("closeClips");
            _closeReversesOpen = Find("closeReversesOpen");
            _preview = new UISequencePreviewSession();

            Undo.undoRedoPerformed += OnUndo;
            EditorSceneManager.sceneSaving += OnSceneSaving;
            PrefabStage.prefabSaving += OnPrefabSaving;
            PrefabStage.prefabStageClosing += OnPrefabClosing;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += StopPreview;
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndo;
            EditorSceneManager.sceneSaving -= OnSceneSaving;
            PrefabStage.prefabSaving -= OnPrefabSaving;
            PrefabStage.prefabStageClosing -= OnPrefabClosing;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= StopPreview;
            Pause();
            _preview.Dispose();
        }

        protected override void BuildInspector(VisualElement root)
        {
            var panel = AlicizaEditorUI.CreatePanel(null);
            root.Add(panel);
            var binding = new AlicizaEnumField(Find("bindingMode"));
            AlicizaEditorUI.AddRow(panel.Body, "Binding", binding);
            var unscaled = new AlicizaPillToggle();
            unscaled.BindProperty(Find("useUnscaledTime"));
            AlicizaEditorUI.AddRow(panel.Body, "Unscaled Time", unscaled).Caption.tooltip =
                "Use real time for runtime playback, including when the game is paused or slowed.";

            var toolbar = MakeToolbar();
            panel.Body.Add(toolbar);
            _openButton = AddButton(toolbar, "Open", () => SelectMode(true), "Edit and preview the entrance timeline.");
            _closeButton = AddButton(toolbar, "Close", () => SelectMode(false), "Edit and preview the exit timeline.");
            AddButton(toolbar, "To Start", () => Seek(0f), "Move the playhead to zero and preview the first frame.");
            _playButton = AddButton(toolbar, "Play", TogglePreview, PlayTooltip);
            _timeLabel = AlicizaEditorUI.CreateValueLabel(string.Empty);
            _timeLabel.style.flexGrow = 1f;
            _timeLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            _timeLabel.tooltip = "Playhead time / total timeline duration, in seconds.";
            toolbar.Add(_timeLabel);
            AddButton(toolbar, "Restore", StopPreview, "End preview and restore the targets' original values.");

            _reverseToggle = new AlicizaPillToggle();
            _reverseToggle.SetValueWithoutNotify(_closeReversesOpen.boolValue);
            _reverseToggle.RegisterValueChangedCallback(evt =>
            {
                _closeReversesOpen.boolValue = evt.newValue;
                _selected = -1;
                Commit(true, rebuildTracks: true);
            });
            _reverseRow = AlicizaEditorUI.AddRow(panel.Body, "Reverse Open", _reverseToggle);
            _reverseRow.Caption.tooltip = ReverseTooltip;

            _timeline = new UISequenceTimelineView();
            _timeline.ClipSelected += SelectClip;
            _timeline.ClipMoved += SetClipTime;
            _timeline.CursorMoved += Seek;
            _timeline.DuplicateRequested += DuplicateClip;
            _timeline.DeleteRequested += RemoveClip;
            panel.Body.Add(_timeline);

            var commands = MakeToolbar();
            commands.style.justifyContent = Justify.FlexEnd;
            _addClip = AlicizaEditorUI.CreateIconButton("+", "Add a clip at the playhead");
            _addClip.clicked += AddClip;
            commands.Add(_addClip);
            panel.Body.Add(commands);
            _previewHint = AlicizaEditorUI.CreateHint(string.Empty);
            panel.Body.Add(_previewHint);

            var details = AlicizaEditorUI.CreateStaticSection("Selected Clip");
            _details = details.Body;
            panel.Body.Add(details);
            root.RegisterCallback<DetachFromPanelEvent>(_ => StopPreview());
            RefreshTimeline(true, rebuildTracks: true);
        }

        private static VisualElement MakeToolbar()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.flexWrap = Wrap.Wrap;
            row.style.marginTop = 4f;
            row.style.marginBottom = 4f;
            return row;
        }

        private static Button AddButton(VisualElement row, string caption, System.Action clicked, string tooltip = null,
            AlicizaButtonTone tone = AlicizaButtonTone.Neutral)
        {
            Button button = AlicizaEditorUI.CreateTextButton(caption, tooltip, tone);
            button.clicked += clicked;
            row.Add(button);
            return button;
        }

        private void SelectMode(bool opening)
        {
            if (_opening == opening) return;
            StopPreview();
            _opening = opening;
            _selected = -1;
            _cursor = 0f;
            RefreshTimeline(true, rebuildTracks: true);
        }

        private void RefreshTimeline(bool rebuildDetails, bool rebuildTracks = false)
        {
            bool reversed = Reversed;
            List<UISequenceClip> clips = ClipData;
            _issues.Clear();
            _validation.Prepare(clips, issues: _issues, reversed: reversed);
            if (reversed) _selected = -1;
            else if (_selected >= clips.Count) _selected = clips.Count - 1;

            _timeline.ReadOnly = reversed;
            _timeline.Refresh(reversed ? Mirror(clips) : clips, _issues, _validation.Duration, rebuildTracks);
            if (rebuildTracks)
            {
                _timeline.Select(_selected);
                _openButton.EnableInClassList("alicia-button--accent", _opening);
                _closeButton.EnableInClassList("alicia-button--accent", !_opening);
                _reverseRow.style.display = _opening ? DisplayStyle.None : DisplayStyle.Flex;
                _reverseToggle.SetValueWithoutNotify(_closeReversesOpen.boolValue);
                _addClip.style.display = reversed ? DisplayStyle.None : DisplayStyle.Flex;
            }
            SetCursor(_cursor);
            UpdateSelection(rebuildDetails);
        }

        /// <summary>
        /// 倒放展示用的片段：与打开片段一一对应（下标不变，问题提示仍能对上），按倒放轴镜像；
        /// 回调不倒放，以停用样式留在镜像位置。
        /// </summary>
        private List<UISequenceClip> Mirror(List<UISequenceClip> clips)
        {
            float axis = _validation.ReverseAxis;
            _mirror.Clear();
            foreach (UISequenceClip clip in clips)
            {
                bool callback = clip.action is UISequenceCallbackAction;
                _mirror.Add(new UISequenceClip
                {
                    enabled = clip.enabled && !callback,
                    target = clip.target,
                    start = Mathf.Max(0f, axis - clip.start - (callback ? 0f : clip.duration)),
                    duration = clip.duration,
                    ease = clip.ease,
                    curve = clip.curve,
                    action = clip.action,
                });
            }
            return _mirror;
        }

        private void SelectClip(int index)
        {
            if (_selected == index) return;
            _selected = index;
            _timeline.Select(index);
            UpdateSelection(true);
        }

        private void UpdateSelection(bool rebuildDetails)
        {
            if (rebuildDetails) BuildDetails();
            if (_issueLabel == null) return;

            string text = string.Empty;
            foreach (UISequenceTimeline.Issue issue in _issues)
            {
                if (issue.Index != _selected) continue;
                text = issue.Message;
                break;
            }
            _issueLabel.text = text;
            _issueLabel.style.display = text.Length == 0 ? DisplayStyle.None : DisplayStyle.Flex;
        }

        private void BuildDetails()
        {
            _details.Clear();
            _issueLabel = null;
            if (Reversed)
            {
                _details.Add(AlicizaEditorUI.CreateHint(ReverseTooltip + " Edit clips on the Open tab."));
                return;
            }
            if (_selected < 0)
            {
                _details.Add(AlicizaEditorUI.CreateHint("Select a clip to edit it."));
                return;
            }

            int index = _selected;
            UISequenceClip data = ClipData[index];
            SerializedProperty clip = Clips.GetArrayElementAtIndex(index);
            SerializedProperty enabledProperty = clip.FindPropertyRelative("enabled");
            var enabled = new AlicizaPillToggle();
            enabled.SetValueWithoutNotify(enabledProperty.boolValue);
            enabled.RegisterValueChangedCallback(evt =>
            {
                enabledProperty.boolValue = evt.newValue;
                Commit(false);
            });
            AlicizaEditorUI.AddRow(_details, "Enabled", enabled);

            if (data.action is not UISequenceCallbackAction)
            {
                var targetField = new ObjectField
                {
                    objectType = typeof(GameObject),
                    allowSceneObjects = !EditorUtility.IsPersistent(_transition),
                    value = data.target != null ? data.target.gameObject : null,
                };
                targetField.style.flexGrow = 1f;
                targetField.RegisterValueChangedCallback(evt => SetTarget(index, (GameObject)evt.newValue));
                AlicizaEditorUI.AddRow(_details, "Target", targetField);
            }

            var actionField = new AlicizaEnumField(UISequenceActionPicker.Title(data.action, data.target),
                anchor => ShowActions(anchor, index));
            actionField.AddToClassList("alicia-control--grow");
            AlicizaEditorUI.AddRow(_details, "Action", actionField);

            _issueLabel = AlicizaEditorUI.CreateHint(string.Empty);
            _details.Add(_issueLabel);
            AddSeconds(clip.FindPropertyRelative("start"), "Start (s)");
            SerializedProperty actionProperty = clip.FindPropertyRelative("action");
            switch (data.action)
            {
                case UISequenceCallbackAction:
                    var snap = new AlicizaPillToggle();
                    snap.BindProperty(actionProperty.FindPropertyRelative("invokeOnSnap"));
                    AlicizaEditorUI.AddRow(_details, "Invoke On Snap", snap);
                    SerializedProperty callback = actionProperty.FindPropertyRelative("callback");
                    var eventField = new PropertyField(callback);
                    eventField.BindProperty(callback);
                    eventField.TrackPropertyValue(callback, _ => _timeline.RefreshEventTarget(index, ClipData[index]));
                    _details.Add(eventField);
                    break;
                case UISequencePropertyAction property:
                    AddSeconds(clip.FindPropertyRelative("duration"), "Duration (s)");
                    AddEase(clip);
                    AddEndpoints(actionProperty, property.ValueFormat);
                    AddCustomFields(actionProperty);
                    break;
            }
        }

        private void ShowActions(Rect anchor, int index)
        {
            UISequenceClip data = ClipData[index];
            Component component = data.target;
            GameObject node = component != null ? component.gameObject : null;
            if (data.action is UISequenceCallbackAction callback)
            {
                component = null;
                var receiver = UISequenceActionPicker.EventTarget(callback) as GameObject;
                node = receiver != null ? receiver : _transition.gameObject;
            }
            UISequenceActionPicker.Show(anchor, node, data.action, component, (action, target) => SetAction(index, action, target));
        }

        private void AddSeconds(SerializedProperty property, string label)
        {
            var field = new FloatField { value = property.floatValue, isDelayed = true };
            field.style.flexGrow = 1f;
            field.RegisterValueChangedCallback(evt =>
            {
                property.floatValue = evt.newValue;
                Commit(false);
            });
            AlicizaEditorUI.AddRow(_details, label, field);
        }

        private void AddEnum(SerializedProperty property, string label, string[] options = null, bool rebuildDetails = false)
        {
            var field = new AlicizaEnumField(options ?? property.enumDisplayNames, property.enumValueIndex);
            field.RegisterValueChangedCallback(evt =>
            {
                property.enumValueIndex = evt.newValue;
                if (rebuildDetails) Commit(true);
                else ApplyClipChanges();
            });
            AlicizaEditorUI.AddRow(_details, label, field);
        }

        private void AddEase(SerializedProperty clip)
        {
            SerializedProperty ease = clip.FindPropertyRelative("ease");
            int index = System.Array.IndexOf(Eases, (UITransitionEase)ease.intValue);
            var field = new AlicizaEnumField(EaseNames, Mathf.Max(0, index));
            field.RegisterValueChangedCallback(evt =>
            {
                ease.intValue = (int)Eases[evt.newValue];
                Commit(true);
            });
            AlicizaEditorUI.AddRow(_details, "Ease", field);
            if (ease.intValue != (int)UITransitionEase.Custom) return;

            SerializedProperty curve = clip.FindPropertyRelative("curve");
            var curveField = new CurveField { value = curve.animationCurveValue };
            curveField.style.flexGrow = 1f;
            curveField.RegisterValueChangedCallback(evt =>
            {
                curve.animationCurveValue = evt.newValue;
                Commit(false);
            });
            AlicizaEditorUI.AddRow(_details, "Curve", curveField).Caption.tooltip =
                "Progress over normalized time (0..1). Values may overshoot or return, e.g. 0→1→0 for a punch.";
        }

        private void AddEndpoints(SerializedProperty action, UISequenceValueFormat format)
        {
            SerializedProperty from = action.FindPropertyRelative("fromMode");
            SerializedProperty to = action.FindPropertyRelative("toMode");
            AddEnum(from, "From", FromOptions, true);
            if (from.enumValueIndex == (int)UISequenceStartValue.Value)
                AddValueField(action.FindPropertyRelative("fromValue"), format, "From Value");
            AddEnum(to, "To", ToOptions, true);
            if (to.enumValueIndex == (int)UISequenceEndValue.Value)
                AddValueField(action.FindPropertyRelative("toValue"), format, "To Value");
        }

        private void AddValueField(SerializedProperty property, UISequenceValueFormat format, string label)
        {
            Vector4 value = property.vector4Value;
            VisualElement field;
            switch (format)
            {
                case UISequenceValueFormat.Float:
                    var scalar = new FloatField { value = value.x, isDelayed = true };
                    scalar.RegisterValueChangedCallback(evt => WriteValue(property, new Vector4(evt.newValue, 0f, 0f, 0f)));
                    field = scalar;
                    break;
                case UISequenceValueFormat.Vector2:
                    var vector2 = new Vector2Field { value = value };
                    vector2.RegisterValueChangedCallback(evt => WriteValue(property, evt.newValue));
                    field = vector2;
                    break;
                case UISequenceValueFormat.Vector3:
                    var vector3 = new Vector3Field { value = value };
                    vector3.RegisterValueChangedCallback(evt => WriteValue(property, evt.newValue));
                    field = vector3;
                    break;
                default:
                    var color = new ColorField { value = value };
                    color.RegisterValueChangedCallback(evt => WriteValue(property, evt.newValue));
                    field = color;
                    break;
            }
            AlicizaEditorUI.AddRow(_details, label, field).AddToClassList("alicia-sequence-value-row");
        }

        private void WriteValue(SerializedProperty property, Vector4 value)
        {
            property.vector4Value = value;
            Commit(false);
        }

        private void AddBoundProperty(SerializedProperty property)
        {
            var field = new PropertyField(property);
            field.BindProperty(property);
            field.RegisterValueChangeCallback(_ => OnBoundClipChanged());
            _details.Add(field);
        }

        private void AddCustomFields(SerializedProperty action)
        {
            using SerializedProperty child = action.Copy();
            using SerializedProperty end = action.GetEndProperty();
            bool enterChildren = true;
            while (child.NextVisible(enterChildren) && !SerializedProperty.EqualContents(child, end))
            {
                enterChildren = false;
                if (child.name is "fromMode" or "toMode" or "fromValue" or "toValue") continue;
                AddBoundProperty(child.Copy());
            }
        }

        private void SetTarget(int index, GameObject node)
        {
            UISequenceClip data = ClipData[index];
            SerializedProperty clip = Clips.GetArrayElementAtIndex(index);
            Component component = node != null ? node.transform : null;
            if (data.action is UISequencePropertyAction property)
            {
                Component match = null;
                if (node != null)
                {
                    foreach (Component candidate in node.GetComponents(property.TargetType))
                    {
                        if (!property.CanBind(candidate)) continue;
                        match = candidate;
                        break;
                    }
                }

                if (match != null) component = match;
                else clip.FindPropertyRelative("action").managedReferenceValue = null;
            }
            clip.FindPropertyRelative("target").objectReferenceValue = component;
            Commit(true, rebuildTracks: true);
        }

        private void SetAction(int index, UISequenceAction action, Component component)
        {
            UISequenceClip data = ClipData[index];
            if (action is UISequenceCallbackAction)
            {
                if (data.action is UISequenceCallbackAction) return;
                component = null;
            }
            else if (data.action?.GetType() == action.GetType() && data.target == component) return;
            SerializedProperty clip = Clips.GetArrayElementAtIndex(index);
            clip.FindPropertyRelative("target").objectReferenceValue = component;
            SerializedProperty actionProperty = clip.FindPropertyRelative("action");
            if (action is UISequencePropertyAction property)
            {
                property.fromValue = property.DefaultValue;
                property.toValue = property.DefaultValue;
                property.fromMode = _opening ? UISequenceStartValue.Value : UISequenceStartValue.Original;
                property.toMode = _opening ? UISequenceEndValue.Original : UISequenceEndValue.Value;
            }
            actionProperty.managedReferenceValue = action;
            Commit(true, rebuildTracks: true);
        }

        private void AddClip()
        {
            InsertClip(Clips.arraySize, new UISequenceClip { start = _cursor, target = _transition.transform });
            _timeline.Focus();
        }

        private void DuplicateClip()
        {
            UISequenceClip source = ClipData[_selected];
            UISequenceAction action = source.action == null
                ? null
                : (UISequenceAction)JsonUtility.FromJson(JsonUtility.ToJson(source.action), source.action.GetType());
            InsertClip(_selected + 1, new UISequenceClip
            {
                enabled = source.enabled,
                target = action is UISequenceCallbackAction ? null : source.target,
                start = source.action is UISequenceCallbackAction ? source.start : source.start + source.duration,
                duration = source.duration,
                ease = source.ease,
                curve = source.curve,
                action = action,
            });
        }

        private void InsertClip(int index, UISequenceClip data)
        {
            Clips.InsertArrayElementAtIndex(index);
            SerializedProperty clip = Clips.GetArrayElementAtIndex(index);
            clip.FindPropertyRelative("enabled").boolValue = data.enabled;
            clip.FindPropertyRelative("target").objectReferenceValue = data.target;
            clip.FindPropertyRelative("start").floatValue = data.start;
            clip.FindPropertyRelative("duration").floatValue = data.duration;
            clip.FindPropertyRelative("ease").intValue = (int)data.ease;
            clip.FindPropertyRelative("curve").animationCurveValue = data.curve ?? AnimationCurve.Linear(0f, 0f, 1f, 1f);
            clip.FindPropertyRelative("action").managedReferenceValue = data.action;
            _selected = index;
            Commit(true, rebuildTracks: true);
        }

        private void RemoveClip()
        {
            Clips.DeleteArrayElementAtIndex(_selected);
            Commit(true, rebuildTracks: true);
        }

        private void SetClipTime(int index, float start, float duration)
        {
            SerializedProperty clip = Clips.GetArrayElementAtIndex(index);
            clip.FindPropertyRelative("start").floatValue = start;
            clip.FindPropertyRelative("duration").floatValue = duration;
            Commit(true);
        }

        private void Commit(bool rebuildDetails, bool rebuildTracks = false)
        {
            ApplyClipChanges();
            RefreshTimeline(rebuildDetails, rebuildTracks);
        }

        private void ApplyClipChanges()
        {
            StopPreview();
            serializedObject.ApplyModifiedProperties();
        }

        private void OnBoundClipChanged()
        {
            StopPreview();
            RefreshTimeline(false);
        }

        private void OnUndo()
        {
            StopPreview();
            if (_timeline == null) return;
            serializedObject.Update();
            RefreshTimeline(true, rebuildTracks: true);
        }

        private void Seek(float time)
        {
            Pause();
            SetCursor(time);
            if (BeginPreview()) _preview.Sample(_cursor);
        }

        private void TogglePreview()
        {
            if (_playing)
            {
                Pause();
                return;
            }
            if (!BeginPreview()) return;
            _playFrom = _cursor < _validation.Duration ? _cursor : 0f;
            SetCursor(_playFrom);
            _preview.Sample(_cursor);
            if (_validation.Duration <= 0f) return;
            _playStartedAt = EditorApplication.timeSinceStartup;
            _playing = true;
            _playButton.text = "Pause";
            _playButton.tooltip = "Pause the preview at the current frame.";
            EditorApplication.update += TickPreview;
        }

        private bool BeginPreview()
        {
            bool active = _preview.Begin(ClipData, Reversed);
            _previewHint.text = active ? string.Empty : "Preview needs a scene or Prefab Mode target and an available Animation Mode.";
            _previewHint.style.display = active ? DisplayStyle.None : DisplayStyle.Flex;
            return active;
        }

        private void TickPreview()
        {
            if (!_preview.IsActive)
            {
                Pause();
                return;
            }
            SetCursor(_playFrom + (float)(EditorApplication.timeSinceStartup - _playStartedAt));
            _preview.Sample(_cursor);
            if (_cursor >= _validation.Duration) Pause();
        }

        private void SetCursor(float time)
        {
            _cursor = Mathf.Clamp(time, 0f, _validation.Duration);
            _timeline.SetCursor(_cursor);
            _timeLabel.text = $"{_cursor:0.00} / {_validation.Duration:0.00}s";
        }

        private void Pause()
        {
            if (!_playing) return;
            EditorApplication.update -= TickPreview;
            _playing = false;
            _playButton.text = "Play";
            _playButton.tooltip = PlayTooltip;
        }

        private void StopPreview()
        {
            Pause();
            _preview.Stop();
            if (_previewHint != null) _previewHint.style.display = DisplayStyle.None;
        }

        private void OnSceneSaving(UnityEngine.SceneManagement.Scene scene, string path) => StopPreview();
        private void OnPrefabSaving(GameObject root) => StopPreview();
        private void OnPrefabClosing(PrefabStage stage) => StopPreview();
        private void OnPlayModeStateChanged(PlayModeStateChange change) => StopPreview();
    }
}
