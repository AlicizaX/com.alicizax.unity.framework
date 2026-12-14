using System;
using System.Collections.Generic;
using AlicizaX.UI.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace AlicizaX.UI.Editor
{
    internal sealed class UISequenceTimelineView : VisualElement
    {
        private const float TitleWidth = 148f;
        private const float TrackHeight = 26f;
        private const int TickCount = 6;
        private static readonly string ShortcutHint = Application.platform == RuntimePlatform.OSXEditor
            ? "Cmd+D to duplicate · Delete or Backspace to remove"
            : "Ctrl+D to duplicate · Delete or Backspace to remove";

        private enum ClipCommand
        {
            None,
            Duplicate,
            Delete,
        }

        private sealed class ClipBar
        {
            internal VisualElement Bar;
            internal VisualElement Lane;
            internal VisualElement ResizeHandle;
            internal UISequenceClip Clip;
            internal Label Text;
            internal Label TrackTitle;
            internal float Start;
            internal float Duration;
        }

        private readonly ScrollView _scroll;
        private readonly VisualElement _ruler;
        private readonly Label[] _ticks = new Label[TickCount + 1];
        private readonly VisualElement _rows = new();
        private readonly VisualElement _playhead = new() { pickingMode = PickingMode.Ignore };
        private readonly List<ClipBar> _bars = new();
        private readonly Dictionary<UISequenceTimeline.ChannelKey, VisualElement> _lanes = new();
        private readonly HashSet<int> _invalid = new();
        private int _selected = -1;
        private int _dragIndex = -1;
        private bool _resize;
        private float _pointerStart;
        private float _dragStart;
        private float _dragDuration;
        private float _range = 0.5f;
        private float _cursor;
        private float _duration;

        /// <summary>只读：片段不能选中、拖动或删除，仍可拖动播放头预览。在 Refresh(rebuildTracks: true) 之前设置。</summary>
        internal bool ReadOnly { get; set; }

        internal event Action<int> ClipSelected;
        internal event Action<int, float, float> ClipMoved;
        internal event Action<float> CursorMoved;
        internal event Action DuplicateRequested;
        internal event Action DeleteRequested;

        internal UISequenceTimelineView()
        {
            focusable = true;
            tabIndex = 0;
            RegisterCallback<KeyDownEvent>(OnKeyDown);
            RegisterCallback<ValidateCommandEvent>(evt => HandleCommand(evt, EditorCommand(evt.commandName), validate: true));
            RegisterCallback<ExecuteCommandEvent>(evt => HandleCommand(evt, EditorCommand(evt.commandName)));

            _scroll = new ScrollView(ScrollViewMode.Vertical);
            _scroll.style.maxHeight = 310f;
            _scroll.style.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.13f, 0.14f, 0.16f) : new Color(0.78f, 0.79f, 0.81f);
            Add(_scroll);

            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.height = 24f;
            _scroll.Add(header);
            header.Add(MakeTitle("Target / Action"));
            _ruler = MakeLane();
            header.Add(_ruler);
            _ruler.RegisterCallback<GeometryChangedEvent>(_ => PositionPlayhead());
            for (int i = 0; i <= TickCount; i++)
            {
                float fraction = i / (float)TickCount;
                var tick = new Label($"{_range * fraction:0.##}") { pickingMode = PickingMode.Ignore };
                tick.style.position = Position.Absolute;
                tick.style.left = new Length(fraction * 100f, LengthUnit.Percent);
                tick.style.translate = new Translate(new Length(i == TickCount ? -25f : 3f), 0);
                tick.style.top = 3f;
                tick.style.fontSize = 9;
                _ruler.Add(tick);
                _ticks[i] = tick;
            }

            _scroll.Add(_rows);
            _playhead.style.position = Position.Absolute;
            _playhead.style.top = 0f;
            _playhead.style.bottom = 0f;
            _playhead.style.width = 1f;
            _playhead.style.backgroundColor = new Color(0.46f, 0.76f, 1f);
            _scroll.Add(_playhead);
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            if (evt.altKey || evt.shiftKey) return;
            ClipCommand command = evt.keyCode switch
            {
                KeyCode.D when evt.actionKey => ClipCommand.Duplicate,
                KeyCode.Delete or KeyCode.Backspace => ClipCommand.Delete,
                _ => ClipCommand.None,
            };
            HandleCommand(evt, command);
        }

        private static ClipCommand EditorCommand(string name) => name switch
        {
            "Duplicate" => ClipCommand.Duplicate,
            "Delete" or "SoftDelete" => ClipCommand.Delete,
            _ => ClipCommand.None,
        };

        private void HandleCommand(EventBase evt, ClipCommand command, bool validate = false)
        {
            if (command == ClipCommand.None || ReadOnly) return;
            evt.StopPropagation();
            evt.PreventDefault();
            if (validate || _selected < 0 || _dragIndex >= 0) return;
            if (command == ClipCommand.Duplicate) DuplicateRequested?.Invoke();
            else DeleteRequested?.Invoke();
        }

        internal void Refresh(IReadOnlyList<UISequenceClip> clips, IReadOnlyList<UISequenceTimeline.Issue> issues,
            float duration, bool rebuildTracks)
        {
            _duration = duration;
            float range = Mathf.Max(0.5f, duration + Mathf.Min(0.5f, duration * 0.1f));
            for (int i = 0; i < clips.Count; i++)
            {
                UISequenceClip clip = clips[i];
                float end = clip.start + (clip.action is UISequenceCallbackAction ? 0f : clip.duration);
                if (float.IsFinite(end)) range = Mathf.Max(range, end);
            }

            bool reflow = range != _range;
            if (reflow)
            {
                _range = range;
                for (int i = 0; i <= TickCount; i++) _ticks[i].text = $"{_range * (i / (float)TickCount):0.##}";
            }

            if (rebuildTracks) RebuildTracks(clips);
            _invalid.Clear();
            for (int i = 0; i < issues.Count; i++) _invalid.Add(issues[i].Index);
            for (int i = 0; i < clips.Count; i++)
            {
                ClipBar entry = _bars[i];
                UISequenceClip clip = clips[i];
                entry.Clip = clip;
                entry.Bar.EnableInClassList("alicia-sequence-clip--invalid", _invalid.Contains(i));
                entry.Bar.EnableInClassList("alicia-sequence-clip--disabled", !clip.enabled);
                if (i != _dragIndex) Place(entry, clip.start, clip.duration, reflow || rebuildTracks);
            }
        }

        private void RebuildTracks(IReadOnlyList<UISequenceClip> clips)
        {
            _dragIndex = -1;
            _bars.Clear();
            _lanes.Clear();
            _rows.Clear();
            for (int i = 0; i < clips.Count; i++) AddClip(clips[i], i);
            if (clips.Count == 0)
            {
                Label empty = AlicizaX.Editor.UIToolkit.AlicizaEditorUI.CreateHint("Add a clip to start the timeline.");
                empty.style.marginLeft = 8f;
                empty.style.marginBottom = 6f;
                _rows.Add(empty);
            }
        }

        private static Label MakeTitle(string title)
        {
            var label = new Label(title) { tooltip = title };
            label.style.width = TitleWidth;
            label.style.flexShrink = 0f;
            label.style.unityTextAlign = TextAnchor.MiddleLeft;
            label.style.paddingLeft = 7f;
            label.style.overflow = Overflow.Hidden;
            label.style.textOverflow = TextOverflow.Ellipsis;
            label.style.whiteSpace = WhiteSpace.NoWrap;
            label.style.fontSize = 10;
            return label;
        }

        private VisualElement MakeLane()
        {
            var lane = new VisualElement();
            lane.style.flexGrow = 1f;
            lane.style.minWidth = 0f;
            lane.style.overflow = Overflow.Hidden;
            lane.generateVisualContent += context =>
            {
                var painter = context.painter2D;
                painter.strokeColor = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.12f) : new Color(0f, 0f, 0f, 0.18f);
                painter.lineWidth = 1f;
                painter.BeginPath();
                for (int i = 0; i <= TickCount; i++)
                {
                    float x = lane.contentRect.width * i / TickCount;
                    painter.MoveTo(new Vector2(x, 0f));
                    painter.LineTo(new Vector2(x, lane.contentRect.height));
                }
                painter.Stroke();
            };
            lane.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                lane.CapturePointer(evt.pointerId);
                Focus();
                Scrub(lane, evt.position.x);
                evt.PreventDefault();
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (lane.HasPointerCapture(evt.pointerId)) Scrub(lane, evt.position.x);
            });
            lane.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
            });
            return lane;
        }

        private void AddClip(UISequenceClip clip, int index)
        {
            string title = ClipTitle(clip);
            Label trackTitle = null;
            VisualElement lane;
            if (clip.target != null && clip.action is UISequencePropertyAction property)
            {
                var key = new UISequenceTimeline.ChannelKey(clip.target, property.PropertyKey);
                if (!_lanes.TryGetValue(key, out lane))
                {
                    lane = AddLane(MakeTitle(title));
                    _lanes.Add(key, lane);
                }
            }
            else
            {
                trackTitle = MakeTitle(title);
                lane = AddLane(trackTitle);
            }

            bool marker = clip.action is UISequenceCallbackAction;
            var bar = new VisualElement { tooltip = ReadOnly ? title : ClipTooltip(title) };
            bar.AddToClassList("alicia-sequence-clip");
            bar.EnableInClassList("alicia-sequence-clip--marker", marker);
            lane.Add(bar);

            var entry = new ClipBar { Bar = bar, Lane = lane, TrackTitle = trackTitle };
            if (!marker)
            {
                entry.Text = new Label { pickingMode = PickingMode.Ignore };
                entry.Text.AddToClassList("alicia-sequence-clip__duration");
                bar.Add(entry.Text);
                if (!ReadOnly)
                {
                    entry.ResizeHandle = MakeResizeHandle();
                    bar.Add(entry.ResizeHandle);
                }
            }
            _bars.Add(entry);

            bar.RegisterCallback<PointerDownEvent>(evt => BeginDrag(evt, entry, index));
            bar.RegisterCallback<PointerMoveEvent>(evt => MoveDrag(evt, entry, index));
            bar.RegisterCallback<PointerUpEvent>(evt => EndDrag(evt, entry, index));
            bar.RegisterCallback<PointerCaptureOutEvent>(_ =>
            {
                if (_dragIndex != index) return;
                ResetDrag(entry);
                Place(entry, entry.Clip.start, entry.Clip.duration);
            });
        }

        internal void RefreshEventTarget(int index, UISequenceClip clip)
        {
            ClipBar entry = _bars[index];
            entry.Clip = clip;
            string title = ClipTitle(clip);
            if (entry.TrackTitle.text == title) return;
            entry.TrackTitle.text = title;
            entry.TrackTitle.tooltip = title;
            entry.Bar.tooltip = ClipTooltip(title);
        }

        private static string ClipTitle(UISequenceClip clip)
        {
            string action = UISequenceActionPicker.Title(clip.action, clip.target);
            if (clip.action is UISequenceCallbackAction callback)
            {
                UnityEngine.Object receiver = UISequenceActionPicker.EventTarget(callback);
                return receiver != null ? $"{receiver.name} · {action}" : action;
            }
            string target = clip.target != null ? clip.target.gameObject.name : "Target";
            return $"{target} · {action}";
        }

        private static string ClipTooltip(string title) => $"{title}\nDrag to move\n{ShortcutHint}";

        private static VisualElement MakeResizeHandle()
        {
            var handle = new VisualElement { tooltip = "Drag to adjust duration" };
            handle.AddToClassList("alicia-sequence-clip__resize");
            for (int i = 0; i < 2; i++)
            {
                var grip = new VisualElement { pickingMode = PickingMode.Ignore };
                grip.AddToClassList("alicia-sequence-clip__grip");
                handle.Add(grip);
            }
            return handle;
        }

        private VisualElement AddLane(Label trackTitle)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.height = TrackHeight;
            row.style.borderBottomWidth = 1f;
            row.style.borderBottomColor = new Color(0.5f, 0.5f, 0.5f, 0.16f);
            trackTitle.AddToClassList("alicia-sequence-track-title");
            row.Add(trackTitle);
            var lane = MakeLane();
            row.Add(lane);
            _rows.Add(row);
            return lane;
        }

        private void Scrub(VisualElement lane, float screenX)
        {
            if (lane.contentRect.width <= 0f) return;
            float ratio = (screenX - lane.worldBound.xMin) / lane.contentRect.width;
            CursorMoved?.Invoke(Mathf.Clamp(ratio * _range, 0f, _duration));
        }

        private void BeginDrag(PointerDownEvent evt, ClipBar entry, int index)
        {
            if (evt.button != 0 || ReadOnly) return;
            bool resize = ReferenceEquals(evt.target, entry.ResizeHandle);
            Focus();
            ClipSelected?.Invoke(index);

            _dragIndex = index;
            _pointerStart = evt.position.x;
            _dragStart = entry.Clip.start;
            _dragDuration = entry.Clip.duration;
            _resize = resize;
            entry.Bar.AddToClassList("alicia-sequence-clip--dragging");
            entry.Bar.EnableInClassList("alicia-sequence-clip--resizing", resize);
            entry.Bar.CapturePointer(evt.pointerId);
            evt.PreventDefault();
            evt.StopPropagation();
        }

        private void MoveDrag(PointerMoveEvent evt, ClipBar entry, int index)
        {
            if (_dragIndex != index || !entry.Bar.HasPointerCapture(evt.pointerId)) return;
            float delta = (evt.position.x - _pointerStart) * _range / entry.Lane.contentRect.width;
            if (_resize)
            {
                _dragDuration = Mathf.Max(0.01f, entry.Clip.duration + delta);
                SetBarDuration(entry, _dragDuration);
            }
            else
            {
                _dragStart = Mathf.Max(0f, entry.Clip.start + delta);
                SetBarStart(entry, _dragStart);
            }
            evt.StopPropagation();
        }

        private void EndDrag(PointerUpEvent evt, ClipBar entry, int index)
        {
            if (_dragIndex != index || !entry.Bar.HasPointerCapture(evt.pointerId)) return;
            ResetDrag(entry);
            entry.Bar.ReleasePointer(evt.pointerId);
            if (_dragStart != entry.Clip.start || _dragDuration != entry.Clip.duration)
                ClipMoved?.Invoke(index, _dragStart, _dragDuration);
            evt.StopPropagation();
        }

        private void ResetDrag(ClipBar entry)
        {
            _dragIndex = -1;
            entry.Bar.RemoveFromClassList("alicia-sequence-clip--dragging");
            entry.Bar.RemoveFromClassList("alicia-sequence-clip--resizing");
        }

        private void Place(ClipBar entry, float start, float duration, bool reflow = false)
        {
            SetBarStart(entry, start, reflow);
            if (entry.Text != null) SetBarDuration(entry, duration, reflow);
        }

        private void SetBarStart(ClipBar entry, float start, bool reflow = false)
        {
            if (!reflow && entry.Start.Equals(start)) return;
            entry.Start = start;
            float fraction = float.IsFinite(start) ? Mathf.Clamp01(start / _range) : 0f;
            entry.Bar.style.left = new Length(fraction * 100f, LengthUnit.Percent);
        }

        private void SetBarDuration(ClipBar entry, float duration, bool reflow = false)
        {
            bool changed = !entry.Duration.Equals(duration);
            if (!reflow && !changed) return;
            entry.Duration = duration;
            entry.Bar.style.width = new Length(float.IsFinite(duration) ? Mathf.Clamp01(duration / _range) * 100f : 0f, LengthUnit.Percent);
            if (changed || string.IsNullOrEmpty(entry.Text.text)) entry.Text.text = $"{duration:0.##}s";
        }

        private static void PaintSelection(ClipBar entry, bool selected)
        {
            entry.Bar.EnableInClassList("alicia-sequence-clip--selected", selected);
            entry.Lane.parent.EnableInClassList("alicia-sequence-track--selected", selected);
            if (selected) entry.Bar.BringToFront();
        }

        internal void Select(int index)
        {
            if (_selected >= 0 && _selected < _bars.Count) PaintSelection(_bars[_selected], false);
            _selected = index;
            if (_selected >= 0 && _selected < _bars.Count) PaintSelection(_bars[_selected], true);
        }

        internal void SetCursor(float time)
        {
            _cursor = Mathf.Clamp(time, 0f, _duration);
            PositionPlayhead();
        }

        private void PositionPlayhead()
        {
            if (!float.IsFinite(_ruler.layout.width)) return;
            _playhead.style.left = TitleWidth + _ruler.layout.width * (_cursor / _range);
        }
    }
}
