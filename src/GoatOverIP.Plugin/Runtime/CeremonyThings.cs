using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using GoatOverIP.Core.Net;
using HarmonyLib;
using Spine;
using Spine.Unity;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // What followers wear, however a ritual dressed them. Every way the game has of doing that ends in one method, and what it was asked for
    // is all the other machine needs to ask its own for the same.
    internal static class Costumes
    {
        private sealed class Worn { public byte[] Clothes; }

        private static readonly ConditionalWeakTable<Skeleton, Worn> All = new ConditionalWeakTable<Skeleton, Worn>();
        private static readonly PropertyInfo IsHooded = AccessTools.Property(typeof(FollowerOutfit), nameof(FollowerOutfit.IsHooded));
        private static readonly MethodInfo Clone = AccessTools.Method(typeof(object), "MemberwiseClone");

        internal static MethodInfo Method { get; } = AccessTools.GetDeclaredMethods(typeof(FollowerBrain)).Find(method => method.Name == nameof(FollowerBrain.SetFollowerCostume) && method.ReturnType == typeof(Skin));
        private static readonly ParameterInfo[] Parameters = Method.GetParameters();

        // The skeleton comes first and the follower's record last. Of that one only the state matters that decides between two robes.
        internal static void Note(object[] args)
        {
            if (!(args[0] is Skeleton skeleton)) return;
            var w = new NetWriter(64);
            for (int i = 1; i < Parameters.Length - 1; i++)
            {
                if (Parameters[i].ParameterType == typeof(string)) w.WriteString((string)args[i] ?? string.Empty);
                else w.WriteInt32(Convert.ToInt32(args[i]));
            }
            var info = args[args.Length - 1] as FollowerInfo;
            w.WriteBool(info != null);
            w.WriteInt32(info != null ? (int)info.CursedState : 0);
            All.GetOrCreateValue(skeleton).Clothes = w.ToArray();
        }

        internal static byte[] Of(Skeleton skeleton) => All.TryGetValue(skeleton, out Worn worn) ? worn.Clothes : null;

        /// <summary>Like the partner's, whatever the cult's own records say at the moment.</summary>
        internal static void Dress(Follower body, in CastPose wanted)
        {
            if (body.Outfit != null && body.Outfit.IsHooded != wanted.Hooded) IsHooded.SetValue(body.Outfit, wanted.Hooded);
            if (wanted.Clothes == null || wanted.Clothes.Length == 0 || body.Brain?._directInfoAccess == null) return;
            byte[] worn = Of(body.Spine.Skeleton);
            if (worn != null && CeremonyThings.Same(worn, wanted.Clothes)) return;
            body.OverridingOutfit = wanted.Hooded;
            var r = new NetReader(wanted.Clothes);
            var args = new object[Parameters.Length];
            args[0] = body.Spine.Skeleton;
            for (int i = 1; i < Parameters.Length - 1; i++)
            {
                Type type = Parameters[i].ParameterType;
                if (type == typeof(string)) args[i] = r.ReadString();
                else if (type.IsEnum) args[i] = Enum.ToObject(type, r.ReadInt32());
                else args[i] = r.ReadInt32();
            }
            if (r.ReadBool())
            {
                var info = (FollowerInfo)Clone.Invoke(body.Brain._directInfoAccess, null);
                info.CursedState = (Thought)r.ReadInt32();
                args[args.Length - 1] = info;
            }
            Method.Invoke(null, args);
        }

        internal static void Undress(Follower body)
        {
            body.OverridingOutfit = false;
            IsHooded.SetValue(body.Outfit, false);
            body.UpdateOutfit();
        }
    }

    // Whatever a ritual creates exists only on the machine that performs it. The one watching gets a copy for the eye: the same prefab without
    // its scripts, which is placed, shown, coloured, dressed and animated like the original for as long as that one is there.
    internal sealed class CeremonyThings
    {
        private const float Interval = 0.1f, Repeat = 1f;

        private sealed class Thing
        {
            public string Prefab;
            public GameObject Original, Item;
            public byte[] Place, Look;
            public float Told;
            public Vector3 Position, Scale;
            public Quaternion Rotation;
            public readonly Dictionary<string, byte[]> Skins = new Dictionary<string, byte[]>();
            public HashSet<string> Changed = new HashSet<string>();
        }

        private readonly Action<Action<NetWriter>> _send;
        private readonly Func<bool> _performs, _watches;
        private readonly Dictionary<int, Thing> _own = new Dictionary<int, Thing>(), _copies = new Dictionary<int, Thing>();
        private readonly List<int> _gone = new List<int>();
        private readonly HashSet<string> _missing = new HashSet<string>();
        private float _next;
        private int _last;

        internal CeremonyThings(Action<Action<NetWriter>> send, Func<bool> performs, Func<bool> watches)
        {
            _send = send;
            _performs = performs;
            _watches = watches;
        }

        // ---------------- PERFORMING ----------------

        /// <summary>Is it a ritual that creates something right now? Items that can be picked up are LootSyncService's, and what an effect
        /// creates comes with the effect.</summary>
        internal bool IsCreating()
        {
            if (!_performs() || CeremonyEffects.IsRunning) return false;
            foreach (StackFrame frame in new StackTrace(false).GetFrames())
            {
                Type owner = frame.GetMethod()?.DeclaringType;
                while (owner != null && owner.IsNested) owner = owner.DeclaringType;
                if (owner == typeof(InventoryItem)) return false;
                if (owner != null && typeof(Ritual).IsAssignableFrom(owner)) return true;
            }
            return false;
        }

        internal void OnCreated(UnityEngine.Object created)
        {
            if (created is GameObject item && item != null && IsCreating()) Add(item);
        }

        internal void Add(GameObject item)
        {
            if (item == null || !_performs() || item.transform is RectTransform || item.GetComponentInChildren<Follower>(true) != null || item.GetComponentInChildren<PlayerFarming>(true) != null) return;
            foreach (Thing known in _own.Values) if (known.Item == item) return;
            _own[++_last] = new Thing { Prefab = EncounterPrefabs.NameOf(item), Item = item };
        }

        private void Tell()
        {
            _gone.Clear();
            foreach (KeyValuePair<int, Thing> entry in _own)
            {
                Thing thing = entry.Value;
                if (thing.Item == null)
                {
                    _gone.Add(entry.Key);
                    continue;
                }
                if (thing.Original == null) thing.Original = EncounterPrefabs.Find(thing.Prefab);
                if (thing.Original == null) continue;
                byte[] place = PlaceOf(thing.Item), look = LookOf(thing);
                // Said again now and then, for somebody who did not watch yet.
                if (Time.unscaledTime < thing.Told + Repeat && Same(place, thing.Place) && Same(look, thing.Look)) continue;
                bool all = Time.unscaledTime >= thing.Told + Repeat || !Same(look, thing.Look);
                if (all) thing.Told = Time.unscaledTime;
                thing.Place = place;
                thing.Look = look;
                _send(w =>
                {
                    w.WriteInt32(entry.Key);
                    w.WriteBool(true);
                    w.WriteString(thing.Prefab);
                    w.WriteBytes(place);
                    w.WriteBool(all);
                    if (all) w.WriteBytes(look);
                });
            }
            foreach (int id in _gone)
            {
                _own.Remove(id);
                _send(w =>
                {
                    w.WriteInt32(id);
                    w.WriteBool(false);
                });
            }
        }

        internal static bool Same(byte[] a, byte[] b) => b != null && ((ReadOnlySpan<byte>)a).SequenceEqual(b);

        private static byte[] PlaceOf(GameObject item)
        {
            var w = new NetWriter(48);
            w.WriteBool(item.activeInHierarchy);
            Write(w, item.transform.position);
            Write(w, item.transform.eulerAngles);
            Write(w, item.transform.lossyScale);
            return w.ToArray();
        }

        // Small movements of an idle animation are not worth a message.
        private static float Round(float value) => Mathf.Round(value * 100f) / 100f;

        private static void Write(NetWriter w, Vector3 value)
        {
            w.WriteSingle(Round(value.x));
            w.WriteSingle(Round(value.y));
            w.WriteSingle(Round(value.z));
        }

        private static void Write(NetWriter w, Color color)
        {
            w.WriteByte((byte)(Mathf.Clamp01(color.r) * 255f));
            w.WriteByte((byte)(Mathf.Clamp01(color.g) * 255f));
            w.WriteByte((byte)(Mathf.Clamp01(color.b) * 255f));
            w.WriteByte((byte)(Mathf.Clamp01(color.a) * 255f));
        }

        private static Color ReadColor(NetReader r) => new Color(r.ReadByte() / 255f, r.ReadByte() / 255f, r.ReadByte() / 255f, r.ReadByte() / 255f);

        // Only the parts that are not as in the prefab.
        private static byte[] LookOf(Thing thing)
        {
            var parts = new List<byte[]>();
            Compare(thing.Item.transform, thing.Original.transform, string.Empty, parts);
            var w = new NetWriter(128);
            w.WriteUInt16((ushort)parts.Count);
            foreach (byte[] part in parts) w.WriteBytes(part);
            return w.ToArray();
        }

        private static void Compare(Transform now, Transform original, string path, List<byte[]> parts)
        {
            bool root = path.Length == 0;
            SpriteRenderer sprite = now.GetComponent<SpriteRenderer>(), plain = original.GetComponent<SpriteRenderer>();
            SkeletonAnimation spine = now.GetComponent<SkeletonAnimation>();
            bool moved = !root && ((now.localPosition - original.localPosition).sqrMagnitude > 1e-4f || (now.localScale - original.localScale).sqrMagnitude > 1e-4f ||
                Quaternion.Angle(now.localRotation, original.localRotation) > 1f);
            bool shown = !root && now.gameObject.activeSelf != original.gameObject.activeSelf;
            bool tinted = sprite != null && plain != null && sprite.color != plain.color;
            bool animated = spine != null && spine.Skeleton != null;
            if (moved || shown || tinted || animated)
            {
                var w = new NetWriter(64);
                w.WriteString(path);
                w.WriteBool(now.gameObject.activeSelf);
                w.WriteBool(moved);
                if (moved)
                {
                    Write(w, now.localPosition);
                    Write(w, now.localEulerAngles);
                    Write(w, now.localScale);
                }
                w.WriteBool(tinted);
                if (tinted) Write(w, sprite.color);
                w.WriteBool(animated);
                if (animated) WriteSpine(w, spine);
                parts.Add(w.ToArray());
            }
            for (int i = 0; i < now.childCount && i < original.childCount; i++)
                if (now.GetChild(i).name == original.GetChild(i).name) Compare(now.GetChild(i), original.GetChild(i), path + i + ".", parts);
        }

        private static void WriteSpine(NetWriter w, SkeletonAnimation spine)
        {
            for (int i = 0; i < 2; i++)
            {
                TrackEntry track = spine.AnimationState?.GetCurrent(i);
                w.WriteString(track?.Animation?.Name ?? string.Empty);
                w.WriteBool(track != null && track.Loop);
            }
            w.WriteSingle(Round(spine.Skeleton.ScaleX));
            Write(w, new Color(spine.Skeleton.R, spine.Skeleton.G, spine.Skeleton.B, spine.Skeleton.A));
            w.WriteBytes(Outfit(spine.Skeleton));
        }

        // Clothes are put together from the pieces of the skins in the file, which both machines have.
        private static byte[] Outfit(Skeleton skeleton)
        {
            var w = new NetWriter(256);
            SkeletonData data = skeleton.Data;
            w.WriteString(skeleton.Skin?.Name ?? string.Empty);
            bool made = skeleton.Skin != null && data.FindSkin(skeleton.Skin.Name) != skeleton.Skin;
            w.WriteBool(made);
            if (made)
            {
                Dictionary<(int, string, Attachment), int> owners = OwnersIn(data);
                var pieces = new List<(int Slot, int Skin, string Name)>();
                foreach (Skin.SkinEntry piece in skeleton.Skin.Attachments)
                    if (piece.Attachment != null && owners.TryGetValue((piece.SlotIndex, piece.Name, piece.Attachment), out int skin)) pieces.Add((piece.SlotIndex, skin, piece.Name));
                w.WriteUInt16((ushort)pieces.Count);
                foreach ((int slot, int skin, string name) in pieces)
                {
                    w.WriteUInt16((ushort)slot);
                    w.WriteUInt16((ushort)skin);
                    w.WriteString(name);
                }
            }
            var colored = new List<int>();
            for (int i = 0; i < skeleton.Slots.Count; i++)
            {
                Slot slot = skeleton.Slots.Items[i];
                if (Mathf.Abs(slot.R - slot.Data.R) + Mathf.Abs(slot.G - slot.Data.G) + Mathf.Abs(slot.B - slot.Data.B) > 0.02f) colored.Add(i);
            }
            w.WriteUInt16((ushort)colored.Count);
            foreach (int i in colored)
            {
                Slot slot = skeleton.Slots.Items[i];
                w.WriteUInt16((ushort)i);
                Write(w, new Color(slot.R, slot.G, slot.B, slot.A));
            }
            return w.ToArray();
        }

        private static readonly ConditionalWeakTable<SkeletonData, Dictionary<(int, string, Attachment), int>> Owners = new ConditionalWeakTable<SkeletonData, Dictionary<(int, string, Attachment), int>>();

        private static Dictionary<(int, string, Attachment), int> OwnersIn(SkeletonData data) => Owners.GetValue(data, all =>
        {
            var found = new Dictionary<(int, string, Attachment), int>();
            for (int i = 0; i < all.Skins.Count; i++)
                foreach (Skin.SkinEntry piece in all.Skins.Items[i].Attachments)
                    if (piece.Attachment != null && !found.ContainsKey((piece.SlotIndex, piece.Name, piece.Attachment))) found[(piece.SlotIndex, piece.Name, piece.Attachment)] = i;
            return found;
        });

        // ---------------- WATCHING ----------------

        internal void Receive(NetReader r)
        {
            int id = r.ReadInt32();
            if (!r.ReadBool())
            {
                Remove(id);
                return;
            }
            string prefab = r.ReadString();
            var place = new NetReader(r.ReadBytes());
            byte[] look = r.ReadBool() ? r.ReadBytes() : null;
            if (!_watches()) return;
            bool made = _copies.TryGetValue(id, out Thing copy);
            // It begins with everything about it.
            if (!made && look == null) return;
            if (!made)
            {
                GameObject original = EncounterPrefabs.Find(prefab);
                if (original == null)
                {
                    if (_missing.Add(prefab)) Plugin.Runtime?.Log.Warn($"[TEMPLE] No prefab '{prefab}' to show what the partner's ritual made.");
                    return;
                }
                _copies[id] = copy = new Thing { Prefab = prefab, Original = original, Item = CopyOf(original) };
            }
            if (copy.Item == null) return;
            bool active = place.ReadBool();
            copy.Position = EncounterValues.ReadVector3(place);
            copy.Rotation = Quaternion.Euler(EncounterValues.ReadVector3(place));
            copy.Scale = EncounterValues.ReadVector3(place);
            if (!made || !copy.Item.activeSelf)
            {
                copy.Item.transform.SetPositionAndRotation(copy.Position, copy.Rotation);
                copy.Item.transform.localScale = copy.Scale;
            }
            if (copy.Item.activeSelf != active) copy.Item.SetActive(active);
            if (look != null) Show(copy, new NetReader(look));
        }

        // Scripts never wake up in it: it is taken apart before it is switched on.
        private static GameObject CopyOf(GameObject original)
        {
            var box = new GameObject("Ceremony copy");
            box.SetActive(false);
            GameObject copy = UnityEngine.Object.Instantiate(original, box.transform);
            for (int pass = 0; pass < 3; pass++)
            {
                Component[] parts = copy.GetComponentsInChildren<Component>(true);
                for (int i = parts.Length - 1; i >= 0; i--)
                    if (parts[i] != null && !IsSeen(parts[i])) UnityEngine.Object.DestroyImmediate(parts[i]);
            }
            copy.SetActive(false);
            copy.transform.SetParent(null, worldPositionStays: false);
            UnityEngine.Object.Destroy(box);
            return copy;
        }

        private static bool IsSeen(Component part)
        {
            Type type = part.GetType();
            if (type.Name.Contains("Collider") || type.Name.Contains("Rigidbody") || type.Name.Contains("Joint")) return false;
            string space = type.Namespace ?? string.Empty;
            return !(part is MonoBehaviour) || space.StartsWith("Spine", StringComparison.Ordinal) || space.StartsWith("UnityEngine", StringComparison.Ordinal) || space.StartsWith("TMPro", StringComparison.Ordinal);
        }

        private static Transform Part(Transform root, string path)
        {
            foreach (string step in path.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int index = int.Parse(step);
                if (index >= root.childCount) return null;
                root = root.GetChild(index);
            }
            return root;
        }

        private static void Show(Thing copy, NetReader r)
        {
            var changed = new HashSet<string>();
            int count = r.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                var part = new NetReader(r.ReadBytes());
                string path = part.ReadString();
                changed.Add(path);
                Transform now = Part(copy.Item.transform, path), original = Part(copy.Original.transform, path);
                if (now == null || original == null) continue;
                bool active = part.ReadBool();
                if (path.Length > 0 && now.gameObject.activeSelf != active) now.gameObject.SetActive(active);
                if (part.ReadBool())
                {
                    now.localPosition = EncounterValues.ReadVector3(part);
                    now.localEulerAngles = EncounterValues.ReadVector3(part);
                    now.localScale = EncounterValues.ReadVector3(part);
                }
                else if (path.Length > 0) PutBack(now, original);
                SpriteRenderer sprite = now.GetComponent<SpriteRenderer>();
                if (part.ReadBool())
                {
                    Color color = ReadColor(part);
                    if (sprite != null) sprite.color = color;
                }
                else if (sprite != null) sprite.color = original.GetComponent<SpriteRenderer>().color;
                if (part.ReadBool()) ShowSpine(copy, path, now.GetComponent<SkeletonAnimation>(), part);
            }
            foreach (string path in copy.Changed)
            {
                if (changed.Contains(path) || path.Length == 0) continue;
                Transform now = Part(copy.Item.transform, path), original = Part(copy.Original.transform, path);
                if (now == null || original == null) continue;
                now.gameObject.SetActive(original.gameObject.activeSelf);
                PutBack(now, original);
                if (now.TryGetComponent(out SpriteRenderer sprite)) sprite.color = original.GetComponent<SpriteRenderer>().color;
            }
            copy.Changed = changed;
        }

        private static void PutBack(Transform now, Transform original)
        {
            now.localPosition = original.localPosition;
            now.localRotation = original.localRotation;
            now.localScale = original.localScale;
        }

        private static void ShowSpine(Thing copy, string path, SkeletonAnimation spine, NetReader r)
        {
            string[] names = new string[2];
            bool[] loops = new bool[2];
            for (int i = 0; i < 2; i++)
            {
                names[i] = r.ReadString();
                loops[i] = r.ReadBool();
            }
            float turned = r.ReadSingle();
            Color color = ReadColor(r);
            byte[] outfit = r.ReadBytes();
            if (spine == null) return;
            spine.Initialize(false);
            Skeleton skeleton = spine.Skeleton;
            if (skeleton == null || spine.AnimationState == null) return;
            if (!copy.Skins.TryGetValue(path, out byte[] worn) || !Same(outfit, worn))
            {
                copy.Skins[path] = outfit;
                Wear(skeleton, new NetReader(outfit));
            }
            skeleton.ScaleX = turned;
            skeleton.R = color.r;
            skeleton.G = color.g;
            skeleton.B = color.b;
            skeleton.A = color.a;
            for (int i = 0; i < 2; i++)
            {
                string playing = spine.AnimationState.GetCurrent(i)?.Animation?.Name ?? string.Empty;
                if (playing == (names[i] ?? string.Empty)) continue;
                if (string.IsNullOrEmpty(names[i])) spine.AnimationState.SetEmptyAnimation(i, 0f);
                else if (skeleton.Data.FindAnimation(names[i]) != null) spine.AnimationState.SetAnimation(i, names[i], loops[i]);
            }
        }

        private static void Wear(Skeleton skeleton, NetReader r)
        {
            string name = r.ReadString();
            Skin skin = null;
            if (r.ReadBool())
            {
                skin = new Skin("Ceremony");
                var used = new HashSet<int>();
                for (int i = r.ReadUInt16(); i > 0; i--)
                {
                    int slot = r.ReadUInt16(), owner = r.ReadUInt16();
                    string piece = r.ReadString();
                    if (owner >= skeleton.Data.Skins.Count) continue;
                    Attachment attachment = skeleton.Data.Skins.Items[owner].GetAttachment(slot, piece);
                    if (attachment == null) continue;
                    skin.SetAttachment(slot, piece, attachment);
                    if (!used.Add(owner)) continue;
                    // Without these, what hangs on them stays away, such as a face.
                    foreach (BoneData bone in skeleton.Data.Skins.Items[owner].Bones) if (!skin.Bones.Contains(bone)) skin.Bones.Add(bone);
                    foreach (ConstraintData constraint in skeleton.Data.Skins.Items[owner].Constraints) if (!skin.Constraints.Contains(constraint)) skin.Constraints.Add(constraint);
                }
            }
            else if (!string.IsNullOrEmpty(name)) skin = skeleton.Data.FindSkin(name);
            if (skin != null)
            {
                skeleton.SetSkin(skin);
                skeleton.SetSlotsToSetupPose();
            }
            for (int i = r.ReadUInt16(); i > 0; i--)
            {
                int slot = r.ReadUInt16();
                Color color = ReadColor(r);
                if (slot >= skeleton.Slots.Count) continue;
                Slot colored = skeleton.Slots.Items[slot];
                colored.R = color.r;
                colored.G = color.g;
                colored.B = color.b;
                colored.A = color.a;
            }
        }

        internal void Tick()
        {
            if (_watches())
            {
                float t = 1f - Mathf.Exp(-14f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
                foreach (Thing copy in _copies.Values)
                {
                    if (copy.Item == null) continue;
                    Transform now = copy.Item.transform;
                    now.SetPositionAndRotation(Vector3.Lerp(now.position, copy.Position, t), Quaternion.Slerp(now.rotation, copy.Rotation, t));
                    now.localScale = Vector3.Lerp(now.localScale, copy.Scale, t);
                }
                return;
            }
            if (_own.Count == 0) return;
            if (!_performs()) _own.Clear();
            else if (Time.unscaledTime >= _next)
            {
                _next = Time.unscaledTime + Interval;
                Tell();
            }
        }

        private void Remove(int id)
        {
            if (!_copies.TryGetValue(id, out Thing copy)) return;
            _copies.Remove(id);
            if (copy.Item != null) UnityEngine.Object.Destroy(copy.Item);
        }

        internal void Stop()
        {
            foreach (int id in new List<int>(_copies.Keys)) Remove(id);
            _own.Clear();
        }
    }
}
