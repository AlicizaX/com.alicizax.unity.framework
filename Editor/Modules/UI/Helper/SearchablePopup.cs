using System;
using System.Collections.Generic;
using AlicizaX.Editor.UIToolkit;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace AlicizaX.UI.Editor
{
    internal sealed class SearchablePopup : EditorWindow
    {
        internal readonly struct Item
        {
            internal readonly string Label;
            internal readonly string Detail;
            internal readonly string SearchText;
            internal readonly string Tooltip;
            internal readonly Color Accent;

            internal Item(string label, string detail = null, string keywords = null, Color accent = default)
            {
                Label = label;
                Detail = detail;
                Tooltip = detail == null ? label : $"{label} · {detail}";
                SearchText = keywords == null ? Tooltip : $"{Tooltip} {keywords}";
                Accent = accent;
            }
        }

        private sealed class Row : VisualElement
        {
            private readonly VisualElement _dot = new() { pickingMode = PickingMode.Ignore };
            private readonly Label _label = new() { pickingMode = PickingMode.Ignore };
            private readonly Label _detail = new() { pickingMode = PickingMode.Ignore };
            private int _itemIndex;

            internal Row(Action<int> select)
            {
                AddToClassList("alicia-search-popup__row");
                _dot.AddToClassList("alicia-search-popup__dot");
                _label.AddToClassList("alicia-search-popup__name");
                _detail.AddToClassList("alicia-search-popup__detail");
                Add(_dot);
                Add(_label);
                Add(_detail);
                RegisterCallback<ClickEvent>(evt =>
                {
                    if (evt.button != 0) return;
                    evt.StopPropagation();
                    select(_itemIndex);
                });
            }

            internal void Bind(Item item, int index, bool current)
            {
                _itemIndex = index;
                _dot.style.display = item.Accent.a > 0f ? DisplayStyle.Flex : DisplayStyle.None;
                _dot.style.backgroundColor = item.Accent;
                _label.text = item.Label;
                _detail.text = item.Detail;
                _detail.style.display = item.Detail != null ? DisplayStyle.Flex : DisplayStyle.None;
                tooltip = item.Tooltip;
                EnableInClassList("alicia-search-popup__row--current", current);
            }
        }

        private const float RowHeight = 25f;
        private readonly List<int> _filtered = new();
        private IReadOnlyList<Item> _items;
        private Action<int> _onSelect;
        private int _currentIndex;
        private ListView _list;
        private Label _empty;
        private Label _placeholder;

        internal static void Show(Rect anchorRect, IReadOnlyList<string> labels, int currentIndex, Action<int> onSelect)
        {
            var items = new Item[labels.Count];
            for (int i = 0; i < labels.Count; i++) items[i] = new Item(labels[i]);
            Show(anchorRect, items, currentIndex, onSelect, "Search types");
        }

        internal static void Show(Rect anchorRect, IReadOnlyList<Item> items, int currentIndex, Action<int> onSelect,
            string searchHint)
        {
            anchorRect.position = GUIUtility.GUIToScreenPoint(anchorRect.position);
            float width = Mathf.Clamp(anchorRect.width, 300f, 440f);
            float height = 50f + RowHeight * Mathf.Clamp(items.Count, 2, 12);

            var popup = CreateInstance<SearchablePopup>();
            popup.hideFlags = HideFlags.HideAndDontSave;
            popup._items = items;
            popup._currentIndex = currentIndex;
            popup._onSelect = onSelect;
            popup.Build(searchHint);
            popup.ShowAsDropDown(anchorRect, new Vector2(width, height));
            if (Event.current != null) GUIUtility.ExitGUI();
        }

        private void OnEnable() => AssemblyReloadEvents.beforeAssemblyReload += Close;
        private void OnDisable() => AssemblyReloadEvents.beforeAssemblyReload -= Close;

        private void Build(string searchHint)
        {
            VisualElement root = rootVisualElement;
            AlicizaEditorTheme.Apply(root);
            root.AddToClassList("alicia-search-popup");
            root.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);

            var searchBox = new VisualElement();
            searchBox.AddToClassList("alicia-search-popup__search");
            var search = new ToolbarSearchField { tooltip = searchHint };
            _placeholder = new Label(searchHint) { pickingMode = PickingMode.Ignore };
            _placeholder.AddToClassList("alicia-search-popup__placeholder");
            searchBox.Add(search);
            searchBox.Add(_placeholder);
            root.Add(searchBox);

            _list = new ListView
            {
                itemsSource = _filtered,
                fixedItemHeight = RowHeight,
                selectionType = SelectionType.Single,
                makeItem = () => new Row(Select),
                bindItem = BindRow,
            };
            _list.AddToClassList("alicia-search-popup__list");
            root.Add(_list);

            _empty = AlicizaEditorUI.CreateHint("No matches");
            _empty.AddToClassList("alicia-search-popup__empty");
            root.Add(_empty);
            Filter(string.Empty);
            search.RegisterValueChangedCallback(evt =>
            {
                Filter(evt.newValue);
                RevealSelection();
            });
            search.schedule.Execute(() =>
            {
                search.Q<TextField>().Focus();
                RevealSelection();
            });
        }

        private void BindRow(VisualElement element, int index)
        {
            int itemIndex = _filtered[index];
            ((Row)element).Bind(_items[itemIndex], itemIndex, itemIndex == _currentIndex);
        }

        private void Filter(string query)
        {
            string[] terms = query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            _list.ClearSelection();
            _filtered.Clear();
            int selected = -1;
            for (int i = 0; i < _items.Count; i++)
            {
                if (!Matches(_items[i].SearchText, terms)) continue;
                if (terms.Length == 0 && i == _currentIndex) selected = _filtered.Count;
                _filtered.Add(i);
            }

            _placeholder.style.display = query.Length == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _empty.style.display = _filtered.Count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _list.style.display = _filtered.Count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            _list.RefreshItems();
            _list.selectedIndex = _filtered.Count == 0 ? -1 : Mathf.Max(0, selected);
        }

        private static bool Matches(string text, string[] terms)
        {
            foreach (string term in terms)
                if (text.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            switch (evt.keyCode)
            {
                case KeyCode.Escape:
                    Consume(evt);
                    Close();
                    break;
                case KeyCode.DownArrow:
                case KeyCode.UpArrow:
                    if (_filtered.Count == 0) return;
                    Consume(evt);
                    int step = evt.keyCode == KeyCode.DownArrow ? 1 : -1;
                    _list.selectedIndex = Mathf.Clamp(_list.selectedIndex + step, 0, _filtered.Count - 1);
                    RevealSelection();
                    break;
                case KeyCode.Return:
                case KeyCode.KeypadEnter:
                    if (_list.selectedIndex < 0 || !string.IsNullOrEmpty(Input.compositionString)) return;
                    Consume(evt);
                    Select(_filtered[_list.selectedIndex]);
                    break;
            }
        }

        private static void Consume(KeyDownEvent evt)
        {
            evt.StopPropagation();
            evt.PreventDefault();
        }

        private void RevealSelection()
        {
            if (_list.selectedIndex >= 0) _list.ScrollToItem(_list.selectedIndex);
        }

        private void Select(int index)
        {
            Close();
            _onSelect(index);
        }
    }
}
