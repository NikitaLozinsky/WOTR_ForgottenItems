using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Kingmaker.Blueprints;
using Kingmaker.ElementsSystem;

namespace ForgottenItems
{
    // Обходит граф объектов одного блюпринта через рефлексию и сообщает обо всех ссылках на другие блюпринты.
    // Зачем рефлексия: ссылки на предметы лежат в сотнях разных классов (лут-паки, экшены диалогов,
    // компоненты юнитов...) и перечислять их вручную — значит гарантированно что-то пропустить.
    //
    // Каждая ссылка приходит с «держателем» и путём поля — ровно в том виде, в каком их видно в
    // JSON-дампе блюпринтов, чтобы одни и те же правила (Classifier) работали и здесь, и в
    // tools/build_items_list.py. Держатель — ближайший объект, у которого в JSON был бы "$type":
    // игра сериализует блюпринты с TypeNameHandling.Auto (Kingmaker.Blueprints.JsonSystem.Json),
    // а это значит — объект, реальный тип которого отличается от объявленного типа поля
    // (компонент, экшен, условие), либо сам блюпринт. Путь — от держателя вниз, массивы как [].
    internal sealed class ReferenceWalker
    {
        // Защита от патологически больших графов у одного блюпринта
        private const int MaxNodesPerRoot = 250_000;

        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private readonly Dictionary<Type, FieldInfo[]> _fieldCache = new Dictionary<Type, FieldInfo[]>();
        private readonly Dictionary<Type, bool> _skipCache = new Dictionary<Type, bool>();
        private readonly Dictionary<Type, Type> _elementTypeCache = new Dictionary<Type, Type>();
        private readonly Dictionary<Type, Func<object, string>> _guidGetters = new Dictionary<Type, Func<object, string>>();
        private readonly HashSet<object> _visited = new HashSet<object>(ReferenceComparer.Instance);
        private readonly Stack<Node> _stack = new Stack<Node>();

        private struct Node
        {
            public object Value;
            public string Owner; // имя типа держателя
            public string Path;  // путь поля от держателя: "Body.m_PrimaryHand", "Items[].m_Item"
        }

        // onRef(guid, owner, path)
        public void Collect(SimpleBlueprint root, Action<string, string, string> onRef)
        {
            _visited.Clear();
            _stack.Clear();
            _visited.Add(root);
            _stack.Push(new Node { Value = root, Owner = root.GetType().Name, Path = "" });

            int processed = 0;
            while (_stack.Count > 0)
            {
                if (++processed > MaxNodesPerRoot)
                {
                    Main.Log.Warning($"{root.name}: превышен лимит узлов обхода, блюпринт просмотрен частично");
                    break;
                }

                var node = _stack.Pop();
                var type = node.Value.GetType();

                // Коллекции (массивы, List...) прозрачны: держатель прежний, к пути добавляется []
                if (IsCollection(type))
                {
                    var elementType = ElementType(type);
                    var path = node.Path + "[]";
                    foreach (var element in (IEnumerable)node.Value)
                        Visit(element, elementType, node.Owner, path, root, onRef);
                    continue;
                }

                foreach (var field in GetFields(type))
                {
                    object child;
                    try { child = field.GetValue(node.Value); }
                    catch { continue; }
                    var path = node.Path.Length == 0 ? field.Name : node.Path + "." + field.Name;
                    Visit(child, field.FieldType, node.Owner, path, root, onRef);
                }
            }
        }

        private void Visit(object value, Type declaredType, string owner, string path, SimpleBlueprint root,
            Action<string, string, string> onRef)
        {
            if (value == null) return;

            // Обычная ссылка на блюпринт (BlueprintItemReference и прочие наследники)
            if (value is BlueprintReferenceBase reference)
            {
                var guid = GetGuid(reference);
                if (guid != null) onRef(guid, owner, path);
                return;
            }

            // Прямая ссылка на объект блюпринта — фиксируем, но внутрь не идём:
            // он будет обойдён отдельно как самостоятельный корень
            if (value is SimpleBlueprint bp)
            {
                if (!ReferenceEquals(bp, root))
                {
                    var guid = Guids.Normalize(bp.AssetGuid.ToString());
                    if (guid != null) onRef(guid, owner, path);
                }
                return;
            }

            var type = value.GetType();
            if (ShouldSkip(type)) return;

            // Здесь в JSON стоял бы "$type": объект становится новым держателем, путь начинается заново
            if (type != declaredType)
            {
                owner = type.Name;
                path = "";
            }

            // Упакованные структуры каждый раз новые — «посещённость» для них не отслеживаем (циклов в них не бывает)
            if (type.IsValueType || _visited.Add(value))
                _stack.Push(new Node { Value = value, Owner = owner, Path = path });
        }

        // ---------- Какие типы обходить ----------

        // KeyValuePair тоже лежит в System.Collections.Generic, но перечисляемым не является —
        // его обходим как обычную структуру (поля key/value)
        private static bool IsCollection(Type t) =>
            t.IsArray || (t.IsGenericType && t.Namespace == "System.Collections.Generic" && typeof(IEnumerable).IsAssignableFrom(t));

        private Type ElementType(Type t)
        {
            if (_elementTypeCache.TryGetValue(t, out var cached)) return cached;
            var result = t.IsArray
                ? t.GetElementType()
                : t.GetInterfaces()
                      .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                      ?.GetGenericArguments()[0]
                  ?? typeof(object);
            _elementTypeCache[t] = result;
            return result;
        }

        // «Лист» — тип, который точно не может содержать ссылку на блюпринт
        private static bool IsLeaf(Type t) =>
            t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t.Name == "BlueprintGuid";

        private bool ShouldSkip(Type t)
        {
            if (_skipCache.TryGetValue(t, out var skip)) return skip;
            skip = ComputeSkip(t);
            _skipCache[t] = skip;
            return skip;
        }

        private static bool ComputeSkip(Type t)
        {
            if (IsLeaf(t) || t.IsPointer) return true;

            // Коллекции примитивов (например, byte[]) пропускаем, остальные обходим
            if (t.IsArray) return IsLeaf(t.GetElementType());
            if (IsCollection(t)) return t.GetGenericArguments().All(IsLeaf);

            if (typeof(Delegate).IsAssignableFrom(t) || typeof(MemberInfo).IsAssignableFrom(t)) return true;

            // Ассеты Unity (спрайты, префабы, звуки) — предметов в них нет.
            // Исключение на случай, если компоненты/элементы блюпринтов наследуются от ScriptableObject.
            if (typeof(UnityEngine.Object).IsAssignableFrom(t)
                && !typeof(BlueprintComponent).IsAssignableFrom(t)
                && !typeof(Element).IsAssignableFrom(t))
                return true;

            var ns = t.Namespace ?? "";
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                return t.GetGenericArguments().All(IsLeaf);
            if (ns.StartsWith("System") || ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro") || ns.StartsWith("Newtonsoft"))
                return true;

            // Локализованные строки — только ключи текста
            if (ns == "Kingmaker.Localization") return true;

            return false;
        }

        private FieldInfo[] GetFields(Type t)
        {
            if (_fieldCache.TryGetValue(t, out var cached)) return cached;

            // GetFields не отдаёт приватные поля базовых классов, поэтому поднимаемся по иерархии сами —
            // многие ссылки на предметы лежат именно в приватных полях вроде m_Item
            var list = new List<FieldInfo>();
            for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (var f in cur.GetFields(InstanceFields))
                {
                    if (IsLeaf(f.FieldType)) continue;
                    // [NonSerialized] обычно означает рантайм-кэш, а не данные блюпринта.
                    // Но если поле сериализуется в JSON через [JsonProperty], оставляем его.
                    if (f.IsNotSerialized && !HasJsonProperty(f)) continue;
                    list.Add(f);
                }
            }

            var result = list.ToArray();
            _fieldCache[t] = result;
            return result;
        }

        private static bool HasJsonProperty(FieldInfo f) =>
            f.GetCustomAttributes(false).Any(a => a.GetType().Name == "JsonPropertyAttribute");

        // ---------- Извлечение GUID из ссылки ----------

        private string GetGuid(BlueprintReferenceBase reference)
        {
            var t = reference.GetType();
            if (!_guidGetters.TryGetValue(t, out var getter))
            {
                getter = BuildGuidGetter(t);
                _guidGetters[t] = getter;
            }
            return getter(reference);
        }

        // ПРОВЕРИТЬ в декомпиляции BlueprintReferenceBase, где лежит GUID.
        // Пробуем по очереди: строковое поле guid → свойство Guid → поле deserializedGuid.
        private static Func<object, string> BuildGuidGetter(Type t)
        {
            var stringField = FindField(t, "guid");
            var guidProperty = t.GetProperty("Guid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var deserializedField = FindField(t, "deserializedGuid");

            if (stringField == null && guidProperty == null && deserializedField == null)
                throw new MissingMemberException(t.FullName, "guid / Guid / deserializedGuid");

            return obj =>
            {
                string result = null;
                if (stringField != null && stringField.FieldType == typeof(string))
                    result = Guids.Normalize(stringField.GetValue(obj) as string);
                if (result == null && guidProperty != null)
                    result = Guids.Normalize(guidProperty.GetValue(obj)?.ToString());
                if (result == null && deserializedField != null)
                    result = Guids.Normalize(deserializedField.GetValue(obj)?.ToString());
                return result;
            };
        }

        private static FieldInfo FindField(Type t, string name)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                var f = cur.GetField(name, InstanceFields);
                if (f != null) return f;
            }
            return null;
        }
    }

    // Сравнение объектов строго по ссылке (в .NET Framework 4.8 готового такого нет)
    internal sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new ReferenceComparer();
        bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
