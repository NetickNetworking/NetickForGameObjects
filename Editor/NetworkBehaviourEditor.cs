using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Netick.Unity;
using UnityEditor;
using UnityEngine;
#if ODIN_INSPECTOR
using Sirenix.OdinInspector.Editor;
#endif

namespace Netick.Unity.Editor
{
    /// <summary>The NetworkBehaviour inspector. While editing it shows the serialized defaults of [Networked]
    /// properties; while playing, their live values, read through the woven getters, with the generated backing fields
    /// hidden. Collections list their items and structs their fields, read-only. With Odin Inspector in the project
    /// (ODIN_INSPECTOR), Odin draws the ordinary fields, so its attributes work on network behaviours.</summary>
    [CustomEditor(typeof(NetworkBehaviour), editorForChildClasses: true)]
#if ODIN_INSPECTOR
    public sealed class NetworkBehaviourEditor : OdinEditor
#else
    public sealed class NetworkBehaviourEditor : UnityEditor.Editor
#endif
    {
        private const int          MaxDepth = 6, MaxItems = 256, MaxInline = 8;
        private const BindingFlags Members  = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private delegate Span<T> SpanGetter<TStruct, T>(ref TStruct value);

        private sealed class Member
        {
            public string              Name;
            public Type                Type;
            public FieldInfo           Field;
            public Func<object, Array> Items;
            public object Get(object holder) => Field != null ? Field.GetValue(holder) : Items(holder);
        }

        private static readonly Dictionary<string, bool>   _open        = new();
        private static readonly Dictionary<Type, Member[]> _members     = new();
        private static readonly Dictionary<Type, bool>     _plainStruct = new();
        private static readonly StringBuilder              _text        = new();

        private PropertyInfo[]  _networked;
        private string[]        _backingNames;
        private HashSet<string> _backing;

        public override bool RequiresConstantRepaint() => Application.isPlaying;

#if ODIN_INSPECTOR
        protected override void OnEnable()
        {
            base.OnEnable();
            FindNetworked();
        }
#else
        private void OnEnable() => FindNetworked();
#endif

        private void FindNetworked()
        {
            var props   = new List<PropertyInfo>();
            var backing = new List<string>();
            var seen    = new HashSet<string>();
            for (Type t = target.GetType(); t != null && t != typeof(NetworkBehaviour); t = t.BaseType)
                foreach (var p in t.GetProperties(Members | BindingFlags.DeclaredOnly))
                    if (p.GetCustomAttribute(typeof(Networked)) != null && seen.Add(p.Name))
                    {
                        props.Add(p);
                        backing.Add($"<{p.Name}>k__BackingField");
                    }

            _networked    = props.ToArray();
            _backingNames = backing.ToArray();
            _backing      = new HashSet<string>(backing);
        }

        private static readonly List<SetupProblem> _problems = new();

        public override void OnInspectorGUI()
        {
            if (!Application.isPlaying)
            {
                SetupChecks.CheckBehaviour((NetworkBehaviour)target, _problems);
                SetupChecks.Draw(_problems);
            }

#if ODIN_INSPECTOR
            Tree.BeginDraw(true);
            foreach (InspectorProperty property in Tree.EnumerateTree(false))
                if (!_backing.Contains(property.Name))
                    property.Draw();
            Tree.EndDraw();
            serializedObject.Update();
#else
            serializedObject.Update();
            DrawPropertiesExcluding(serializedObject, _backingNames);
#endif

            if (_networked.Length > 0)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Networked", EditorStyles.boldLabel);

                var  beh  = (NetworkBehaviour)target;
                bool live = Application.isPlaying && beh.Object != null && beh.Object.IsValid;

                EditorGUI.indentLevel++;
                for (int i = 0; i < _networked.Length; i++)
                {
                    var p = _networked[i];
                    if (live)
                        DrawLive(beh, p);
                    else
                    {
                        var sp = serializedObject.FindProperty(_backingNames[i]);
                        if (sp != null)
                            DrawStarting(sp, p);
                        else
                            EditorGUILayout.LabelField(p.Name, Describe(p));
                    }
                }

                EditorGUI.indentLevel--;
            }

            serializedObject.ApplyModifiedProperties();
        }

        private static void DrawStarting(SerializedProperty sp, PropertyInfo p)
        {
            EditorGUILayout.PropertyField(sp, new GUIContent(p.Name), true);
            int capacity = p.GetCustomAttribute<Networked>().Capacity;
            if (capacity > 0 && sp.isArray && sp.arraySize > capacity)
                sp.arraySize = capacity;
        }

        private void DrawLive(NetworkBehaviour beh, PropertyInfo p)
        {
            object value;
            try
            {
                value = p.GetValue(beh);
            }
            catch
            {
                EditorGUILayout.LabelField(p.Name, "<unavailable>");
                return;
            }

            DrawValue(p.Name, value, p.PropertyType, target.GetType().FullName + "." + p.Name, 0);
        }

        private static void DrawValue(string label, object value, Type type, string path, int depth)
        {
            bool collection = value != null && IsCollection(type);
            if (depth >= MaxDepth || (!collection && !IsPlainStruct(type)))
            {
                EditorGUILayout.LabelField(label, Text(value, type));
                return;
            }

            Rect row = EditorGUILayout.GetControlRect();
            EditorGUI.LabelField(row, " ", collection ? Summary(value, type) : Text(value, type));
            _open.TryGetValue(path, out bool open);
            bool now = EditorGUI.Foldout(row, open, label, true);
            if (now != open)
                _open[path] = now;
            if (!now)
                return;

            EditorGUI.indentLevel++;
            if (collection)
                DrawItems((IEnumerable)value, path, depth);
            else
                foreach (Member member in MembersOf(type))
                    DrawValue(member.Name, member.Get(value), member.Type, path + "." + member.Name, depth + 1);
            EditorGUI.indentLevel--;
        }

        private static void DrawItems(IEnumerable items, string path, int depth)
        {
            int index = 0;
            foreach (object item in items)
            {
                if (index == MaxItems)
                {
                    EditorGUILayout.LabelField(" ", "...");
                    break;
                }

                Type type = item.GetType();
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                {
                    Type[] kv    = type.GetGenericArguments();
                    object key   = type.GetProperty("Key").GetValue(item);
                    object value = type.GetProperty("Value").GetValue(item);
                    DrawValue(Text(key, kv[0]), value, kv[1], $"{path}[{index}]", depth + 1);
                }
                else
                    DrawValue($"[{index}]", item, type, $"{path}[{index}]", depth + 1);
                index++;
            }

            if (index == 0)
                EditorGUILayout.LabelField(" ", "empty");
        }

        private static bool IsSpan(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Span<>);

        private static bool IsCollection(Type type) => type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);

        private static bool IsPlainStruct(Type type)
        {
            if (_plainStruct.TryGetValue(type, out bool plain))
                return plain;
            plain              = type.IsValueType && !type.IsPrimitive && !type.IsEnum && !IsCollection(type) &&
                    type.GetMethod("ToString", Type.EmptyTypes).DeclaringType == typeof(ValueType) && MembersOf(type).Length > 0;
            _plainStruct[type] = plain;
            return plain;
        }

        private static Member[] MembersOf(Type type)
        {
            if (_members.TryGetValue(type, out Member[] members))
                return members;
            var open = new List<Member>();
            var all  = new List<Member>();
            foreach (FieldInfo field in type.GetFields(Members))
            {
                if (field.Name.StartsWith("<", StringComparison.Ordinal) || field.FieldType.Name.StartsWith("<", StringComparison.Ordinal) || field.FieldType.IsPointer)
                    continue;
                var member = new Member { Name = field.Name, Type = field.FieldType, Field = field };
                all.Add(member);
                if (field.IsPublic)
                    open.Add(member);
            }

            var list = open.Count > 0 ? open : all;
            foreach (PropertyInfo p in type.GetProperties(Members))
            {
                MethodInfo getter = p.GetGetMethod(true);
                if (getter == null || !IsSpan(p.PropertyType) || p.GetCustomAttribute(typeof(Networked)) == null)
                    continue;
                Type item   = p.PropertyType.GetGenericArguments()[0];
                var  reader = typeof(NetworkBehaviourEditor).GetMethod(nameof(SpanReader), BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(type, item);
                list.Add(new Member { Name = p.Name, Type = item.MakeArrayType(), Items = (Func<object, Array>)reader.Invoke(null, new object[] { getter }) });
            }

            members        = list.ToArray();
            _members[type] = members;
            return members;
        }

        // A span cannot be boxed, so reflection cannot return one: call the getter through a typed
        // delegate on a copy of the struct and copy the items out.
        private static Func<object, Array> SpanReader<TStruct, T>(MethodInfo getter) where TStruct : struct
        {
            var get = (SpanGetter<TStruct, T>)Delegate.CreateDelegate(typeof(SpanGetter<TStruct, T>), getter);
            return boxed =>
            {
                var local = (TStruct)boxed;
                return get(ref local).ToArray();
            };
        }

        private static string Text(object value, Type type)
        {
            _text.Clear();
            Append(value, type, 0);
            return _text.ToString();
        }

        private static void Append(object value, Type type, int depth)
        {
            switch (value)
            {
                case null:
                    _text.Append("null");
                    return;
                case UnityEngine.Object unityObject:
                    _text.Append(unityObject ? unityObject.name : "null");
                    return;
                case float f:
                    _text.Append(f.ToString("0.###", CultureInfo.InvariantCulture));
                    return;
                case double d:
                    _text.Append(d.ToString("0.###", CultureInfo.InvariantCulture));
                    return;
            }

            if (value is Array array && array.Length <= MaxInline && depth < MaxDepth)
            {
                Type item = type.GetElementType();
                _text.Append('[');
                for (int i = 0; i < array.Length; i++)
                {
                    if (i > 0)
                        _text.Append(", ");
                    Append(array.GetValue(i), item, depth + 1);
                }

                _text.Append(']');
                return;
            }

            if (IsCollection(type))
            {
                _text.Append(Summary(value, type));
                return;
            }

            if (depth >= MaxDepth || !IsPlainStruct(type))
            {
                _text.Append(value);
                return;
            }

            Member[] members = MembersOf(type);
            _text.Append("{ ");
            for (int i = 0; i < members.Length; i++)
            {
                if (i > 0)
                    _text.Append(", ");
                _text.Append(members[i].Name).Append(" = ");
                Append(members[i].Get(value), members[i].Type, depth + 1);
            }

            _text.Append(" }");
        }

        private static string Summary(object collection, Type type)
        {
            if (collection is Array array)
                return $"{array.Length} items";
            PropertyInfo count    = type.GetProperty("Count");
            PropertyInfo capacity = type.GetProperty("Capacity");
            PropertyInfo length   = type.GetProperty("Length");
            if (count != null && capacity != null)
                return $"{count.GetValue(collection)} of {capacity.GetValue(collection)}";
            if (count != null)
                return $"{count.GetValue(collection)} items";
            return length != null ? $"{length.GetValue(collection)} items" : TypeName(type);
        }

        private static string Describe(PropertyInfo p)
        {
            int capacity = ((Networked)p.GetCustomAttribute(typeof(Networked))).Capacity;
            return capacity > 0 ? $"{TypeName(p.PropertyType)}, capacity {capacity}" : TypeName(p.PropertyType);
        }

        private static string TypeName(Type type)
        {
            if (type == typeof(int))
                return "int";
            if (type == typeof(float))
                return "float";
            if (type == typeof(bool))
                return "bool";
            if (!type.IsGenericType)
                return type.Name;
            string name = type.Name;
            int    tick = name.IndexOf('`');
            var    args = type.GetGenericArguments();
            var    list = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
                list[i] = TypeName(args[i]);
            return (tick >= 0 ? name.Substring(0, tick) : name) + "<" + string.Join(", ", list) + ">";
        }
    }
}
