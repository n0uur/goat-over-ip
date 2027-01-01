using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    // Serializes values that are not plain numbers or strings. The plugin uses the game's own save format.
    public interface IStateCodec
    {
        byte[] Encode<V>(V value);
        V Decode<V>(byte[] bytes);
    }

    public enum MergeRule
    {
        // The latest writer wins.
        Set,
        // Both players' changes to a number add up.
        Add,
        // List that may hold the same value more than once.
        Bag
    }

    public struct SlotRule
    {
        public MergeRule Merge;
        // Differences below this are not worth a packet (values the simulation moves all the time).
        public float Epsilon;
    }

    // One replicated field. The host sends whole values; the client sends what it did to the value,
    // so that changes both players made at the same time can be combined.
    public abstract class StateSlot<T>
    {
        public string Name { get; protected set; }

        public abstract object Capture(T owner);
        public abstract bool Changed(T owner, object shadow);
        public abstract byte[] WriteValue(T owner);
        public abstract void ReadValue(T owner, byte[] value);
        public abstract byte[] WriteChange(T owner, object shadow);
        public abstract void MergeChange(T owner, byte[] change);
    }

    public sealed class ScalarSlot<T, V> : StateSlot<T>
    {
        private sealed class Box { public V Value; }

        private readonly Func<T, V> _get;
        private readonly Action<T, V> _set;
        private readonly IStateCodec _codec;
        private readonly SlotRule _rule;

        public ScalarSlot(string name, Func<T, V> get, Action<T, V> set, IStateCodec codec, SlotRule rule)
        {
            Name = name;
            _get = get;
            _set = set;
            _codec = codec;
            _rule = rule;
        }

        public override object Capture(T owner) => new Box { Value = _get(owner) };

        public override bool Changed(T owner, object shadow)
        {
            V value = _get(owner), old = ((Box)shadow).Value;
            if (typeof(V) == typeof(float) && _rule.Epsilon > 0)
            {
                float a = (float)(object)value, b = (float)(object)old;
                // No distance to something that is not a number is ever large enough.
                if (float.IsNaN(a) || float.IsNaN(b)) return float.IsNaN(a) != float.IsNaN(b);
                // Reaching or leaving zero is an event (starving, empty, lit), however small the step.
                return Math.Abs(a - b) >= _rule.Epsilon || (a == 0f) != (b == 0f);
            }
            return !EqualityComparer<V>.Default.Equals(value, old);
        }

        public override byte[] WriteValue(T owner) => StateValue<V>.Write(_get(owner), _codec);
        public override void ReadValue(T owner, byte[] value) => _set(owner, StateValue<V>.Read(value, _codec));

        public override byte[] WriteChange(T owner, object shadow)
        {
            V value = _get(owner);
            if (_rule.Merge != MergeRule.Add) return StateValue<V>.Write(value, _codec);
            V old = ((Box)shadow).Value;
            if (typeof(V) == typeof(int)) return BitConverter.GetBytes(unchecked((int)(object)value - (int)(object)old));
            return BitConverter.GetBytes((float)(object)value - (float)(object)old);
        }

        public override void MergeChange(T owner, byte[] change)
        {
            if (_rule.Merge != MergeRule.Add)
            {
                ReadValue(owner, change);
                return;
            }
            if (change.Length != 4) throw new FormatException(Name);
            if (typeof(V) == typeof(int))
                _set(owner, (V)(object)unchecked((int)(object)_get(owner) + BitConverter.ToInt32(change, 0)));
            else
                _set(owner, (V)(object)((float)(object)_get(owner) + BitConverter.ToSingle(change, 0)));
        }
    }

    // Reads and replaces the content of a list, or of a list of IDs standing for records.
    public interface IListAccess<T, E>
    {
        // -1 when there is no list.
        int Count(T owner);
        E Get(T owner, int index);
        void Replace(T owner, List<E> items);
    }

    public sealed class ListSlot<T, E> : StateSlot<T>
    {
        private const int MaxItems = 200000;
        private static readonly bool Simple = StateValue<E>.IsSimple;

        private readonly IListAccess<T, E> _list;
        private readonly IStateCodec _codec;
        private readonly bool _bag;

        public ListSlot(string name, IListAccess<T, E> list, IStateCodec codec, MergeRule rule)
        {
            Name = name;
            _list = list;
            _codec = codec;
            _bag = rule == MergeRule.Bag;
        }

        private byte[] Encode(E item) => StateValue<E>.Write(item, _codec);

        // Plain values are kept as they are. Objects can change in place, so their bytes are kept.
        public override object Capture(T owner)
        {
            int count = _list.Count(owner);
            if (count < 0) return null;
            if (Simple)
            {
                var copy = new E[count];
                for (int i = 0; i < count; i++) copy[i] = _list.Get(owner, i);
                return copy;
            }
            return EncodeAll(owner, count);
        }

        private byte[][] EncodeAll(T owner, int count)
        {
            var bytes = new byte[count][];
            for (int i = 0; i < count; i++) bytes[i] = Encode(_list.Get(owner, i));
            return bytes;
        }

        public override bool Changed(T owner, object shadow)
        {
            int count = _list.Count(owner);
            if (shadow == null || count < 0) return (shadow == null) != (count < 0);
            if (count != ((Array)shadow).Length) return true;
            if (Simple)
            {
                var old = (E[])shadow;
                for (int i = 0; i < count; i++)
                    if (!EqualityComparer<E>.Default.Equals(old[i], _list.Get(owner, i))) return true;
                return false;
            }
            var bytes = (byte[][])shadow;
            for (int i = 0; i < count; i++)
                if (!Same(bytes[i], Encode(_list.Get(owner, i)))) return true;
            return false;
        }

        private byte[][] ShadowBytes(object shadow)
        {
            if (shadow == null) return Array.Empty<byte[]>();
            if (shadow is byte[][] bytes && !Simple) return bytes;
            return Array.ConvertAll((E[])shadow, Encode);
        }

        public override byte[] WriteValue(T owner)
        {
            var w = new NetWriter(64);
            int count = _list.Count(owner);
            w.WriteInt32(count);
            for (int i = 0; i < count; i++) w.WriteBytes(Encode(_list.Get(owner, i)));
            return w.ToArray();
        }

        public override void ReadValue(T owner, byte[] value)
        {
            var r = new NetReader(value);
            int count = r.ReadInt32();
            if (count < 0)
            {
                _list.Replace(owner, null);
                return;
            }
            if (count > MaxItems) throw new FormatException(Name);
            var bytes = new byte[count][];
            for (int i = 0; i < count; i++) bytes[i] = r.ReadBytes();
            Replace(owner, bytes);
        }

        // Scene scripts and native brains hold on to list objects, so unchanged entries keep their object
        // and changed ones are updated in place.
        private void Replace(T owner, IReadOnlyList<byte[]> bytes)
        {
            var result = new List<E>(bytes.Count);
            int count = Math.Max(0, _list.Count(owner));
            var current = new E[count];
            for (int i = 0; i < count; i++) current[i] = _list.Get(owner, i);
            if (Simple)
            {
                foreach (byte[] item in bytes) result.Add(StateValue<E>.Read(item, _codec));
                _list.Replace(owner, result);
                return;
            }

            byte[][] old = EncodeAll(owner, count);
            var used = new bool[count];
            var kept = new bool[bytes.Count];
            for (int i = 0; i < bytes.Count; i++)
            {
                int match = i < count && !used[i] && Same(old[i], bytes[i]) ? i : -1;
                for (int j = 0; match < 0 && j < count; j++)
                    if (!used[j] && Same(old[j], bytes[i])) match = j;
                if (match >= 0) used[match] = true;
                kept[i] = match >= 0;
                result.Add(match >= 0 ? current[match] : default);
            }
            for (int i = 0; i < bytes.Count; i++)
            {
                if (kept[i]) continue;
                E item = StateValue<E>.Read(bytes[i], _codec);
                for (int j = 0; j < count; j++)
                {
                    if (used[j] || !RecordCopy.SameIdentity(current[j], item, i == j)) continue;
                    used[j] = true;
                    RecordCopy.Overwrite(current[j], item);
                    item = current[j];
                    break;
                }
                result[i] = item;
            }
            _list.Replace(owner, result);
        }

        // Change format: replaced (old, new), removed (old), added (new). Positions are not sent:
        // the other side may have changed the list meanwhile.
        public override byte[] WriteChange(T owner, object shadow)
        {
            byte[][] old = ShadowBytes(shadow);
            int count = Math.Max(0, _list.Count(owner));
            byte[][] now = EncodeAll(owner, count);

            var removed = new List<byte[]>();
            var added = new List<byte[]>();
            var remaining = new Dictionary<string, int>();
            foreach (byte[] item in now) remaining[Key(item)] = remaining.TryGetValue(Key(item), out int n) ? n + 1 : 1;
            foreach (byte[] item in old)
            {
                string key = Key(item);
                if (remaining.TryGetValue(key, out int n) && n > 0) remaining[key] = n - 1;
                else removed.Add(item);
            }
            // The last occurrences are the new ones: native code appends.
            for (int i = now.Length - 1; i >= 0; i--)
            {
                string key = Key(now[i]);
                if (remaining[key] <= 0) continue;
                remaining[key]--;
                added.Insert(0, now[i]);
            }

            // An object that changed in place shows up as one removed and one added entry.
            var replaced = new List<(byte[], byte[])>();
            if (!Simple)
            {
                foreach (byte[] item in removed.ToArray())
                {
                    E before = StateValue<E>.Read(item, _codec);
                    int match = added.FindIndex(a => RecordCopy.SameIdentity(before, StateValue<E>.Read(a, _codec),
                        old.Length == now.Length && removed.Count == 1 && added.Count == 1));
                    if (match < 0) continue;
                    replaced.Add((item, added[match]));
                    removed.Remove(item);
                    added.RemoveAt(match);
                }
            }

            var w = new NetWriter(64);
            w.WriteInt32(replaced.Count);
            foreach ((byte[] before, byte[] after) in replaced)
            {
                w.WriteBytes(before);
                w.WriteBytes(after);
            }
            w.WriteInt32(removed.Count);
            foreach (byte[] item in removed) w.WriteBytes(item);
            w.WriteInt32(added.Count);
            foreach (byte[] item in added) w.WriteBytes(item);
            return w.ToArray();
        }

        public override void MergeChange(T owner, byte[] change)
        {
            var r = new NetReader(change);
            int count = Math.Max(0, _list.Count(owner));
            var items = new List<byte[]>(EncodeAll(owner, count));

            for (int n = ReadCount(r); n > 0; n--)
            {
                byte[] before = r.ReadBytes(), after = r.ReadBytes();
                int index = items.FindIndex(i => Same(i, before));
                if (index < 0)
                {
                    // The host changed the same object meanwhile. Match it by identity; the player's action wins.
                    E wanted = StateValue<E>.Read(before, _codec);
                    index = items.FindIndex(i => RecordCopy.SameIdentity(StateValue<E>.Read(i, _codec), wanted, false));
                }
                if (index >= 0) items[index] = after;
            }
            for (int n = ReadCount(r); n > 0; n--)
            {
                byte[] item = r.ReadBytes();
                int index = items.FindIndex(i => Same(i, item));
                if (index < 0 && !Simple)
                {
                    E wanted = StateValue<E>.Read(item, _codec);
                    index = items.FindIndex(i => RecordCopy.SameIdentity(StateValue<E>.Read(i, _codec), wanted, false));
                }
                if (index >= 0) items.RemoveAt(index);
            }
            for (int n = ReadCount(r); n > 0; n--)
            {
                byte[] item = r.ReadBytes();
                // Both machines may add the same unlock or quest because they saw the same event.
                if (_bag || !items.Exists(i => Same(i, item))) items.Add(item);
            }
            Replace(owner, items);
        }

        private int ReadCount(NetReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxItems) throw new FormatException(Name);
            return count;
        }

        private static string Key(byte[] bytes) => Convert.ToBase64String(bytes);
        private static bool Same(byte[] a, byte[] b) => StateBytes.Same(a, b);
    }

    // Arrays, dictionaries and single objects: replaced as a whole.
    public sealed class ObjectSlot<T, V> : StateSlot<T>
    {
        private readonly Func<T, V> _get;
        private readonly Action<T, V> _set;
        private readonly IStateCodec _codec;

        public ObjectSlot(string name, Func<T, V> get, Action<T, V> set, IStateCodec codec)
        {
            Name = name;
            _get = get;
            _set = set;
            _codec = codec;
        }

        public override object Capture(T owner) => WriteValue(owner);
        public override bool Changed(T owner, object shadow) => !StateBytes.Same(WriteValue(owner), (byte[])shadow);
        public override byte[] WriteValue(T owner) => _codec.Encode(_get(owner));

        public override void ReadValue(T owner, byte[] value)
        {
            V next = _codec.Decode<V>(value), current = _get(owner);
            if (current != null && next != null && !(current is System.Collections.ICollection) &&
                RecordCopy.SameIdentity(current, next, true)) RecordCopy.Overwrite(current, next);
            else _set(owner, next);
        }

        public override byte[] WriteChange(T owner, object shadow) => WriteValue(owner);
        public override void MergeChange(T owner, byte[] change) => ReadValue(owner, change);
    }

    internal static class StateBytes
    {
        public static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }

    internal static class StateValue<V>
    {
        public static readonly bool IsSimple = typeof(V).IsPrimitive || typeof(V).IsEnum || typeof(V) == typeof(string);

        public static byte[] Write(V value, IStateCodec codec)
        {
            if (typeof(V) == typeof(bool)) return new[] { (bool)(object)value ? (byte)1 : (byte)0 };
            if (typeof(V) == typeof(int)) return BitConverter.GetBytes((int)(object)value);
            if (typeof(V) == typeof(float)) return BitConverter.GetBytes((float)(object)value);
            if (typeof(V).IsEnum) return BitConverter.GetBytes(Convert.ToInt64(value));
            if (typeof(V) == typeof(string))
            {
                var w = new NetWriter(32);
                w.WriteBool(value != null);
                w.WriteString((string)(object)value);
                return w.ToArray();
            }
            return codec.Encode(value);
        }

        public static V Read(byte[] bytes, IStateCodec codec)
        {
            if (typeof(V) == typeof(bool)) return (V)(object)(Exact(bytes, 1)[0] != 0);
            if (typeof(V) == typeof(int)) return (V)(object)BitConverter.ToInt32(Exact(bytes, 4), 0);
            if (typeof(V) == typeof(float)) return (V)(object)BitConverter.ToSingle(Exact(bytes, 4), 0);
            if (typeof(V).IsEnum) return (V)Enum.ToObject(typeof(V), BitConverter.ToInt64(Exact(bytes, 8), 0));
            if (typeof(V) == typeof(string))
            {
                var r = new NetReader(bytes);
                bool present = r.ReadBool();
                string text = r.ReadString();
                return (V)(object)(present ? text : null);
            }
            return codec.Decode<V>(bytes);
        }

        private static byte[] Exact(byte[] bytes, int length) =>
            bytes.Length == length ? bytes : throw new FormatException(typeof(V).Name);
    }

    public static class RecordCopy
    {
        private static readonly Dictionary<Type, FieldInfo[]> Fields = new Dictionary<Type, FieldInfo[]>();

        private static FieldInfo[] FieldsOf(Type type)
        {
            if (Fields.TryGetValue(type, out FieldInfo[] fields)) return fields;
            var all = new List<FieldInfo>();
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
                all.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            return Fields[type] = all.ToArray();
        }

        // Objects with an int ID are the same record when the IDs match. Others only when they sit in the same place.
        public static bool SameIdentity(object a, object b, bool samePlace)
        {
            if (a == null || b == null || a.GetType() != b.GetType() || a.GetType().IsValueType || a is string) return false;
            foreach (FieldInfo field in FieldsOf(a.GetType()))
                if (field.Name == "ID" && field.FieldType == typeof(int)) return (int)field.GetValue(a) == (int)field.GetValue(b);
            return samePlace;
        }

        public static void Overwrite(object target, object source)
        {
            foreach (FieldInfo field in FieldsOf(target.GetType()))
                if (!typeof(Delegate).IsAssignableFrom(field.FieldType)) field.SetValue(target, field.GetValue(source));
        }
    }

    public sealed class RecordSchema<T>
    {
        public readonly StateSlot<T>[] Slots;
        private readonly Dictionary<string, int> _index = new Dictionary<string, int>();
        // Both machines must agree on slot numbers.
        public readonly uint Hash = 2166136261;

        public RecordSchema(IEnumerable<StateSlot<T>> slots)
        {
            Slots = new List<StateSlot<T>>(slots).ToArray();
            for (int i = 0; i < Slots.Length; i++)
            {
                _index.Add(Slots[i].Name, i);
                foreach (char c in Slots[i].Name) Hash = unchecked((Hash ^ c) * 16777619);
                Hash = unchecked((Hash ^ '|') * 16777619);
            }
        }

        public int IndexOf(string name) => _index.TryGetValue(name, out int index) ? index : -1;

        // Slots for the given fields, in a stable order.
        public static List<StateSlot<T>> FromFields(IEnumerable<FieldInfo> fields, IStateCodec codec, Func<FieldInfo, SlotRule> rule)
        {
            var sorted = new List<FieldInfo>(fields);
            sorted.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            var slots = new List<StateSlot<T>>(sorted.Count);
            MethodInfo create = typeof(RecordSchema<T>).GetMethod(nameof(Create), BindingFlags.NonPublic | BindingFlags.Static);
            foreach (FieldInfo field in sorted)
                slots.Add((StateSlot<T>)create.MakeGenericMethod(field.FieldType).Invoke(null, new object[] { field, codec, rule(field) }));
            return slots;
        }

        private static StateSlot<T> Create<V>(FieldInfo field, IStateCodec codec, SlotRule rule)
        {
            ParameterExpression owner = Expression.Parameter(typeof(T)), value = Expression.Parameter(typeof(V));
            var get = Expression.Lambda<Func<T, V>>(Expression.Field(owner, field), owner).Compile();
            var set = Expression.Lambda<Action<T, V>>(Expression.Assign(Expression.Field(owner, field), value), owner, value).Compile();
            Type type = typeof(V);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return (StateSlot<T>)typeof(RecordSchema<T>).GetMethod(nameof(CreateList), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(null, new object[] { field.Name, get, set, codec, rule });
            if (type.IsValueType || type == typeof(string)) return new ScalarSlot<T, V>(field.Name, get, set, codec, rule);
            return new ObjectSlot<T, V>(field.Name, get, set, codec);
        }

        private static StateSlot<T> CreateList<E>(string name, Func<T, List<E>> get, Action<T, List<E>> set, IStateCodec codec, SlotRule rule) =>
            new ListSlot<T, E>(name, new FieldList<E>(get, set), codec, rule.Merge);

        private sealed class FieldList<E> : IListAccess<T, E>
        {
            private readonly Func<T, List<E>> _get;
            private readonly Action<T, List<E>> _set;

            public FieldList(Func<T, List<E>> get, Action<T, List<E>> set)
            {
                _get = get;
                _set = set;
            }

            public int Count(T owner) => _get(owner)?.Count ?? -1;
            public E Get(T owner, int index) => _get(owner)[index];

            // Native code keeps references to these lists.
            public void Replace(T owner, List<E> items)
            {
                List<E> current = _get(owner);
                if (current == null || items == null)
                {
                    _set(owner, items);
                    return;
                }
                current.Clear();
                current.AddRange(items);
            }
        }
    }
}
