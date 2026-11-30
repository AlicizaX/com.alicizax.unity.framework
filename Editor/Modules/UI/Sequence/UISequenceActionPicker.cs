using System;
using System.Collections.Generic;
using System.Reflection;
using AlicizaX.UI.Runtime;
using UnityEditor;
using UnityEngine;

namespace AlicizaX.UI.Editor
{
    internal static class UISequenceActionPicker
    {
        private static readonly Dictionary<Type, string> MenuPaths = new();
        private static readonly List<(Type Type, UISequencePropertyAction Action)> PropertyActions = new();

        static UISequenceActionPicker()
        {
            foreach (Type type in TypeCache.GetTypesDerivedFrom<UISequenceAction>())
            {
                var menu = type.GetCustomAttribute<UISequenceActionMenuAttribute>();
                if (menu == null || type.IsAbstract || type.ContainsGenericParameters || !type.IsSerializable) continue;
                MenuPaths.Add(type, menu.Path);
                if (typeof(UISequencePropertyAction).IsAssignableFrom(type)
                    && type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, Type.EmptyTypes, null) != null)
                    PropertyActions.Add((type, (UISequencePropertyAction)Activator.CreateInstance(type, true)));
            }
        }

        internal static string Title(UISequenceAction action, Component component)
        {
            if (action == null) return "Choose action";
            Type type = action.GetType();
            string name = MenuPaths.TryGetValue(type, out string path) ? ActionName(path) : ObjectNames.NicifyVariableName(type.Name);
            if (action is not UISequencePropertyAction property || component == null) return name;

            Component[] components = component.GetComponents(property.TargetType);
            return $"{name} · {ComponentLabel(component, Array.IndexOf(components, component), components.Length)}";
        }

        internal static UnityEngine.Object EventTarget(UISequenceCallbackAction action)
        {
            UnityEngine.Object target = null;
            for (int i = 0; i < action.callback.GetPersistentEventCount(); i++)
            {
                UnityEngine.Object listener = action.callback.GetPersistentTarget(i);
                if (listener == null) continue;
                if (listener is Component component) listener = component.gameObject;
                if (target != null && target != listener) return null;
                target = listener;
            }
            return target;
        }

        private static string ActionName(string path) => path[(path.LastIndexOf('/') + 1)..].TrimStart();

        private static string ComponentLabel(Component component, int index, int count)
        {
            string name = component.GetType().Name;
            return count > 1 && index >= 0 ? $"{name} #{index + 1}" : name;
        }

        private static Color Accent(UISequencePropertyAction action)
        {
            if (action.ValueFormat == UISequenceValueFormat.Color) return new Color32(229, 168, 195, 255);

            Type target = action.TargetType;
            if (target == typeof(RectTransform)) return new Color32(153, 208, 202, 255);
            if (target == typeof(CanvasGroup) || target == typeof(UnityEngine.UI.Graphic)) return new Color32(197, 174, 238, 255);
            if (target == typeof(UnityEngine.UI.Image)) return new Color32(238, 211, 145, 255);
            return new Color32(155, 189, 239, 255);
        }

        internal static void Show(Rect anchor, GameObject target, UISequenceAction current, Component currentTarget,
            Action<UISequenceAction, Component> select)
        {
            Type callbackType = typeof(UISequenceCallbackAction);
            string callbackPath = MenuPaths[callbackType];
            var entries = new List<(SearchablePopup.Item Item, Type Type, Component Target)>
            {
                (new SearchablePopup.Item(ActionName(callbackPath), "Callback", callbackPath, new Color32(174, 181, 195, 255)),
                    callbackType, null),
            };

            if (target != null) AddPropertyActions(target, entries);

            entries.Sort(static (a, b) =>
            {
                int order = StringComparer.OrdinalIgnoreCase.Compare(a.Item.Label, b.Item.Label);
                return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(a.Item.Detail, b.Item.Detail);
            });

            Type currentType = current?.GetType();
            int currentIndex = entries.FindIndex(entry => entry.Type == currentType && entry.Target == currentTarget);
            SearchablePopup.Show(anchor, entries.ConvertAll(static entry => entry.Item), currentIndex, index =>
            {
                var (_, type, component) = entries[index];
                select((UISequenceAction)Activator.CreateInstance(type, true), component);
            }, "Search actions or components");
        }

        private static void AddPropertyActions(GameObject target,
            List<(SearchablePopup.Item Item, Type Type, Component Target)> entries)
        {
            foreach ((Type type, UISequencePropertyAction action) in PropertyActions)
            {
                string path = MenuPaths[type];
                string name = ActionName(path);
                string keywords = name == "Fade" ? $"{path} Alpha Opacity" : path;
                Color accent = Accent(action);
                Component[] components = target.GetComponents(action.TargetType);
                for (int i = 0; i < components.Length; i++)
                {
                    Component component = components[i];
                    if (!action.CanBind(component)) continue;
                    var item = new SearchablePopup.Item(name, ComponentLabel(component, i, components.Length), keywords, accent);
                    entries.Add((item, type, component));
                }
            }
        }
    }
}
