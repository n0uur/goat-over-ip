using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Arguments and fields of native combat methods on the wire. Scene objects travel as "that enemy", "that player",
    // "that replicated object" or their place in the room, prefabs by name.
    internal sealed class EncounterValues
    {
        private enum Reference : byte
        {
            None,
            Lamb,
            Goat,
            Enemy,
            Mirrored,
            Room,
            Scene,
            Prefab,
            Listener
        }

        public delegate bool FindOwner(Transform node, out int id, out Transform root);

        private readonly FindOwner _enemyOf;
        private readonly FindOwner _mirroredOf;
        private readonly Func<int, Transform> _enemy;
        private readonly Func<int, Transform> _mirrored;

        public EncounterValues(FindOwner enemyOf, Func<int, Transform> enemy, FindOwner mirroredOf, Func<int, Transform> mirrored)
        {
            _enemyOf = enemyOf;
            _enemy = enemy;
            _mirroredOf = mirroredOf;
            _mirrored = mirrored;
        }

        // ---------------- PLAIN VALUES ----------------

        public static void Write(NetWriter w, Vector3 v)
        {
            w.WriteSingle(v.x);
            w.WriteSingle(v.y);
            w.WriteSingle(v.z);
        }

        public static Vector3 ReadVector3(NetReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        public static void Write(NetWriter w, Quaternion q)
        {
            w.WriteSingle(q.x);
            w.WriteSingle(q.y);
            w.WriteSingle(q.z);
            w.WriteSingle(q.w);
        }

        public static Quaternion ReadQuaternion(NetReader r) =>
            new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        public static unsafe void Write(NetWriter w, UnityEngine.Random.State state)
        {
            int* seed = (int*)&state;
            for (int i = 0; i < 4; i++) w.WriteInt32(seed[i]);
        }

        public static unsafe UnityEngine.Random.State ReadRandom(NetReader r)
        {
            UnityEngine.Random.State state = default;
            int* seed = (int*)&state;
            for (int i = 0; i < 4; i++) seed[i] = r.ReadInt32();
            return state;
        }

        // ---------------- PLACES IN THE ROOM ----------------

        public static Transform RoomRoot
        {
            get
            {
                BiomeGenerator biome = BiomeGenerator.Instance;
                if (biome != null && biome.CurrentRoom != null && biome.CurrentRoom.generateRoom != null)
                    return biome.CurrentRoom.generateRoom.transform;
                return GenerateRoom.Instance != null ? GenerateRoom.Instance.transform : null;
            }
        }

        // Line breaks separate the levels because native object names contain slashes. A leading one means "from the scene".
        public static string PathOf(Transform node)
        {
            Transform room = RoomRoot;
            List<string> levels = new List<string>();
            Transform current = node;
            while (current != null && current != room)
            {
                levels.Add(PlainName(current.name) + "#" + Ordinal(current));
                current = current.parent;
            }
            levels.Reverse();
            return (current == null ? "\n" : string.Empty) + string.Join("\n", levels);
        }

        public static Transform FindPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            bool fromScene = path[0] == '\n';
            string[] levels = (fromScene ? path.Substring(1) : path).Split('\n');
            Transform current = fromScene ? null : RoomRoot;
            if (!fromScene && current == null) return null;
            foreach (string level in levels)
            {
                int mark = level.LastIndexOf('#');
                if (mark < 0 || !int.TryParse(level.Substring(mark + 1), out int ordinal)) return null;
                current = Child(current, level.Substring(0, mark), ordinal);
                if (current == null) return null;
            }
            return current;
        }

        private static int Ordinal(Transform node)
        {
            int ordinal = 0;
            string name = PlainName(node.name);
            foreach (Transform sibling in Siblings(node.parent, node.gameObject.scene))
            {
                if (sibling == node) break;
                if (PlainName(sibling.name) == name) ordinal++;
            }
            return ordinal;
        }

        private static Transform Child(Transform parent, string name, int ordinal)
        {
            foreach (Transform child in Siblings(parent, UnityEngine.SceneManagement.SceneManager.GetActiveScene()))
                if (PlainName(child.name) == name && ordinal-- == 0) return child;
            return null;
        }

        private static IEnumerable<Transform> Siblings(Transform parent, UnityEngine.SceneManagement.Scene scene)
        {
            if (parent != null)
            {
                for (int i = 0; i < parent.childCount; i++) yield return parent.GetChild(i);
                yield break;
            }
            if (!scene.IsValid() || !scene.isLoaded) yield break;
            foreach (GameObject root in scene.GetRootGameObjects()) yield return root.transform;
        }

        public static string PlainName(string name)
        {
            while (name.EndsWith("(Clone)", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 7).TrimEnd();
            return name;
        }

        // ---------------- SCENE OBJECTS ----------------

        public void WriteReference(NetWriter w, UnityEngine.Object value)
        {
            GameObject go = value as GameObject;
            if (go == null && value is Component component && component != null) go = component.gameObject;
            if (go == null)
            {
                w.WriteByte((byte)Reference.None);
                return;
            }
            if (!go.scene.IsValid())
            {
                w.WriteByte((byte)Reference.Prefab);
                w.WriteString(go.name);
                return;
            }
            if (AudioManager.Instance != null && go == AudioManager.Instance.Listener)
            {
                w.WriteByte((byte)Reference.Listener);
                return;
            }
            Transform node = go.transform;
            if (node == RoomRoot)
            {
                w.WriteByte((byte)Reference.Room);
                return;
            }
            PlayerFarming player = go.GetComponentInParent<PlayerFarming>();
            if (player != null)
            {
                w.WriteByte((byte)(player.isLamb ? Reference.Lamb : Reference.Goat));
                w.WriteUInt32(EncounterBody.KeyOf(player.transform, node));
            }
            else if (_mirroredOf(node, out int id, out Transform root))
            {
                w.WriteByte((byte)Reference.Mirrored);
                w.WriteInt32(id);
                w.WriteUInt32(EncounterBody.KeyOf(root, node));
            }
            else if (_enemyOf(node, out id, out root))
            {
                w.WriteByte((byte)Reference.Enemy);
                w.WriteInt32(id);
                w.WriteUInt32(EncounterBody.KeyOf(root, node));
            }
            else
            {
                w.WriteByte((byte)Reference.Scene);
                w.WriteString(PathOf(node));
            }
        }

        public UnityEngine.Object ReadReference(NetReader r, Type expected)
        {
            GameObject go = null;
            switch ((Reference)r.ReadByte())
            {
                case Reference.Lamb: go = PlayerPart(true, r.ReadUInt32()); break;
                case Reference.Goat: go = PlayerPart(false, r.ReadUInt32()); break;
                case Reference.Enemy: go = Part(_enemy(r.ReadInt32()), r.ReadUInt32()); break;
                case Reference.Mirrored: go = Part(_mirrored(r.ReadInt32()), r.ReadUInt32()); break;
                case Reference.Room: go = RoomRoot != null ? RoomRoot.gameObject : null; break;
                case Reference.Scene:
                    Transform found = FindPath(r.ReadString());
                    go = found != null ? found.gameObject : null;
                    break;
                case Reference.Prefab: go = EncounterPrefabs.Find(r.ReadString()); break;
                case Reference.Listener: go = AudioManager.Instance != null ? AudioManager.Instance.Listener : null; break;
            }
            if (go == null) return null;
            if (expected == typeof(GameObject) || expected == typeof(UnityEngine.Object)) return go;
            if (expected == typeof(Transform)) return go.transform;
            Component component = go.GetComponent(expected);
            return component != null ? component : null;
        }

        private static GameObject PlayerPart(bool lamb, uint key)
        {
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && player.isLamb == lamb) return Part(player.transform, key);
            return null;
        }

        private static GameObject Part(Transform root, uint key)
        {
            if (root == null) return null;
            Transform part = EncounterBody.Find(root, key);
            return part != null ? part.gameObject : null;
        }

        // ---------------- TYPED VALUES ----------------

        private static readonly Dictionary<Type, bool> Known = new Dictionary<Type, bool>();
        private static readonly Dictionary<Type, FieldInfo[]> StructFields = new Dictionary<Type, FieldInfo[]>();

        public static bool Supports(Type type)
        {
            if (Known.TryGetValue(type, out bool known)) return known;
            Known[type] = false;
            bool supported = type == typeof(bool) || type == typeof(byte) || type == typeof(int) || type == typeof(uint) ||
                type == typeof(float) || type == typeof(string) || type.IsEnum || type == typeof(AnimationCurve) ||
                typeof(UnityEngine.Object).IsAssignableFrom(type);
            if (!supported && ElementOf(type) is Type element) supported = Supports(element);
            if (!supported && type.IsValueType && !type.IsPrimitive && Nullable.GetUnderlyingType(type) == null)
                supported = Array.TrueForAll(FieldsOf(type), f => Supports(f.FieldType));
            Known[type] = supported;
            return supported;
        }

        private static Type ElementOf(Type type)
        {
            if (type.IsArray && type.GetArrayRank() == 1) return type.GetElementType();
            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;
        }

        private static FieldInfo[] FieldsOf(Type type)
        {
            if (!StructFields.TryGetValue(type, out FieldInfo[] fields))
            {
                fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Array.Sort(fields, (a, b) => string.CompareOrdinal(a.Name, b.Name));
                StructFields.Add(type, fields);
            }
            return fields;
        }

        public void WriteValue(NetWriter w, Type type, object value)
        {
            if (type == typeof(bool)) w.WriteBool((bool)value);
            else if (type == typeof(byte)) w.WriteByte((byte)value);
            else if (type == typeof(int)) w.WriteInt32((int)value);
            else if (type == typeof(uint)) w.WriteUInt32((uint)value);
            else if (type == typeof(float)) w.WriteSingle((float)value);
            else if (type == typeof(string)) w.WriteString((string)value);
            else if (type.IsEnum) w.WriteInt32(Convert.ToInt32(value));
            else if (typeof(UnityEngine.Object).IsAssignableFrom(type)) WriteReference(w, (UnityEngine.Object)value);
            else if (type == typeof(AnimationCurve))
            {
                Keyframe[] keys = (value as AnimationCurve)?.keys ?? Array.Empty<Keyframe>();
                w.WriteUInt16((ushort)keys.Length);
                foreach (Keyframe key in keys)
                {
                    w.WriteSingle(key.time);
                    w.WriteSingle(key.value);
                    w.WriteSingle(key.inTangent);
                    w.WriteSingle(key.outTangent);
                }
            }
            else if (ElementOf(type) is Type element)
            {
                IList list = (IList)value;
                w.WriteBool(list != null);
                if (list == null) return;
                w.WriteUInt16((ushort)list.Count);
                for (int i = 0; i < list.Count; i++) WriteValue(w, element, list[i]);
            }
            else
            {
                foreach (FieldInfo field in FieldsOf(type)) WriteValue(w, field.FieldType, field.GetValue(value));
            }
        }

        public object ReadValue(NetReader r, Type type)
        {
            if (type == typeof(bool)) return r.ReadBool();
            if (type == typeof(byte)) return r.ReadByte();
            if (type == typeof(int)) return r.ReadInt32();
            if (type == typeof(uint)) return r.ReadUInt32();
            if (type == typeof(float)) return r.ReadSingle();
            if (type == typeof(string)) return r.ReadString();
            if (type.IsEnum) return Enum.ToObject(type, r.ReadInt32());
            if (typeof(UnityEngine.Object).IsAssignableFrom(type)) return ReadReference(r, type);
            if (type == typeof(AnimationCurve))
            {
                Keyframe[] keys = new Keyframe[EncounterPackets.ReadCount(r, 16)];
                for (int i = 0; i < keys.Length; i++)
                    keys[i] = new Keyframe(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                return keys.Length == 0 ? null : new AnimationCurve(keys);
            }
            if (ElementOf(type) is Type element)
            {
                if (!r.ReadBool()) return null;
                int count = EncounterPackets.ReadCount(r, 1);
                IList list = type.IsArray ? Array.CreateInstance(element, count) : (IList)Activator.CreateInstance(type);
                for (int i = 0; i < count; i++)
                {
                    object item = ReadValue(r, element);
                    if (type.IsArray) list[i] = item;
                    else list.Add(item);
                }
                return list;
            }
            object result = Activator.CreateInstance(type);
            foreach (FieldInfo field in FieldsOf(type)) field.SetValue(result, ReadValue(r, field.FieldType));
            return result;
        }
    }
}
