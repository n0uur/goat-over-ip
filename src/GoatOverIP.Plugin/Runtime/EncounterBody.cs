using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using Spine;
using Spine.Unity;
using Spine.Unity.Examples;
using UnityEngine;
using AnimationState = Spine.AnimationState;

namespace GoatOverIP.Plugin.Runtime
{
    // The replicated outside of one enemy: which parts of its prefab are switched on (attack hitboxes, telegraphs,
    // shadows, particles), where they are, and what its skeletons play. The client's own hitbox callbacks then hurt
    // the client's own player exactly while the host's attack window is open.
    internal sealed class EncounterBody
    {
        [Flags]
        private enum PartState : ushort
        {
            Active = 1,
            Visible = 2,
            Emitting = 4,
            Ghosting = 8,
            FirstCollider = 16
        }

        [Flags]
        private enum PoseFields : byte
        {
            State = 1,
            Position = 2,
            Rotation = 4,
            Scale = 8
        }

        private const int MaxColliders = 8;
        private const int MaxTracks = 6;
        private const float PoseInterval = 0.05f;

        private sealed class Part
        {
            public uint Key;
            public Transform Transform;
            public Collider2D[] Colliders;
            public Renderer Renderer;
            public ParticleSystem Particles;
            public SkeletonGhost Ghost;
            // Skeleton bones and followers move by themselves on both machines.
            public bool Animated;

            public PartState State;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            // What ever changed since the enemy appeared. The rest is as the prefab made it, there and here.
            public PoseFields Touched;
        }

        private struct TrackMemory
        {
            public TrackEntry Entry;
            public Spine.Animation Animation;
            public float Time;
        }

        private sealed class Skeleton
        {
            public uint Key;
            public SkeletonAnimation Spine;
            public readonly TrackMemory[] Tracks = new TrackMemory[MaxTracks];
            public float ScaleX;
            public float Alpha;
            public float TimeScale;
            public string Skin;
        }

        public readonly Transform Root;
        private readonly List<Part> _parts = new List<Part>();
        private readonly Dictionary<uint, Part> _byKey = new Dictionary<uint, Part>();
        private readonly List<Skeleton> _skeletons = new List<Skeleton>();
        private readonly StateMachine _state;
        private StateMachine.State _lastState;
        private float _nextPose;

        private readonly List<(Part Part, PoseFields Fields)> _changed = new List<(Part, PoseFields)>();
        private readonly List<(Skeleton Skeleton, int Tracks)> _restarted = new List<(Skeleton, int)>();

        public EncounterBody(Transform root)
        {
            Root = root;
            _state = root.GetComponent<StateMachine>();
            Collect(root, ChildKey(0, string.Empty, 0), true);
            foreach (Part part in _parts) Remember(part);
            foreach (Skeleton skeleton in _skeletons) Remember(skeleton);
            if (_state != null) _lastState = _state.CURRENT_STATE;
        }

        // ---------------- STRUCTURE ----------------

        // Same prefab, same keys on both machines.
        private static uint ChildKey(uint parent, string name, int ordinal)
        {
            uint hash = parent ^ 2166136261;
            for (int i = 0; i < name.Length; i++) hash = (hash ^ name[i]) * 16777619;
            return (hash ^ (uint)ordinal) * 16777619;
        }

        private static bool IsRuntimeChild(string name) => name.EndsWith("(Clone)", StringComparison.Ordinal);

        private void Collect(Transform node, uint key, bool isRoot)
        {
            GameObject go = node.gameObject;
            bool nested = !isRoot && go.GetComponent<Health>() != null;
            Part part = new Part
            {
                Key = key,
                Transform = node,
                Colliders = nested ? Array.Empty<Collider2D>() : go.GetComponents<Collider2D>(),
                Particles = nested ? null : go.GetComponent<ParticleSystem>(),
                Ghost = nested ? null : go.GetComponent<SkeletonGhost>(),
                Animated = !isRoot && (nested || go.GetComponent<BoneFollower>() != null || go.GetComponent<SkeletonUtilityBone>() != null)
            };
            if (!nested) part.Renderer = go.GetComponent<Renderer>();
            _parts.Add(part);
            _byKey[key] = part;
            // Eyes, arms and body segments with their own health are enemies of their own.
            if (nested) return;

            SkeletonAnimation spine = go.GetComponent<SkeletonAnimation>();
            if (spine != null) _skeletons.Add(new Skeleton { Key = key, Spine = spine });
            for (int i = 0; i < node.childCount; i++)
            {
                Transform child = node.GetChild(i);
                if (!IsRuntimeChild(child.name)) Collect(child, KeyOfChild(node, child, key), false);
            }
        }

        private static uint KeyOfChild(Transform parent, Transform child, uint parentKey)
        {
            int ordinal = 0;
            string name = child.name;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform sibling = parent.GetChild(i);
                if (sibling == child) break;
                if (sibling.name == name) ordinal++;
            }
            return ChildKey(parentKey, name, ordinal);
        }

        // Key of any object below a root, 0 when it was added at runtime.
        public static uint KeyOf(Transform root, Transform node)
        {
            if (node == root) return ChildKey(0, string.Empty, 0);
            if (node == null || node.parent == null || IsRuntimeChild(node.name)) return 0;
            uint parent = KeyOf(root, node.parent);
            return parent == 0 ? 0 : KeyOfChild(node.parent, node, parent);
        }

        public static Transform Find(Transform root, uint key) => Find(root, ChildKey(0, string.Empty, 0), key);

        private static Transform Find(Transform node, uint nodeKey, uint key)
        {
            if (nodeKey == key) return node;
            for (int i = 0; i < node.childCount; i++)
            {
                Transform child = node.GetChild(i);
                if (IsRuntimeChild(child.name)) continue;
                Transform found = Find(child, KeyOfChild(node, child, nodeKey), key);
                if (found != null) return found;
            }
            return null;
        }

        public Transform Find(uint key) => _byKey.TryGetValue(key, out Part part) ? part.Transform : null;

        public IEnumerable<AnimationState> AnimationStates()
        {
            foreach (Skeleton skeleton in _skeletons)
                if (skeleton.Spine != null && skeleton.Spine.AnimationState != null) yield return skeleton.Spine.AnimationState;
        }

        // ---------------- HOST: WHAT CHANGED ----------------

        private static PartState Read(Part part)
        {
            PartState state = 0;
            if (part.Transform.gameObject.activeSelf) state |= PartState.Active;
            if (part.Renderer != null && part.Renderer.enabled) state |= PartState.Visible;
            if (part.Particles != null && part.Particles.isEmitting) state |= PartState.Emitting;
            if (part.Ghost != null && part.Ghost.ghostingEnabled) state |= PartState.Ghosting;
            for (int i = 0; i < part.Colliders.Length && i < MaxColliders; i++)
                if (part.Colliders[i] != null && part.Colliders[i].enabled) state |= (PartState)((int)PartState.FirstCollider << i);
            return state;
        }

        private static void Remember(Part part)
        {
            part.State = Read(part);
            part.Position = part.Transform.localPosition;
            part.Rotation = part.Transform.localRotation;
            part.Scale = part.Transform.localScale;
        }

        private static void Remember(Skeleton skeleton)
        {
            Spine.Skeleton bones = skeleton.Spine.skeleton;
            skeleton.ScaleX = bones != null ? bones.ScaleX : 1f;
            skeleton.Alpha = bones != null ? bones.A : 1f;
            skeleton.Skin = bones?.Skin?.Name ?? string.Empty;
            skeleton.TimeScale = skeleton.Spine.timeScale;
            AnimationState state = skeleton.Spine.AnimationState;
            for (int i = 0; i < MaxTracks; i++) skeleton.Tracks[i] = Read(state, i);
        }

        private static TrackMemory Read(AnimationState state, int track)
        {
            TrackEntry entry = state != null && track < state.Tracks.Count ? state.GetCurrent(track) : null;
            return entry == null ? default : new TrackMemory { Entry = entry, Animation = entry.Animation, Time = entry.TrackTime };
        }

        // Hitboxes open for a few frames only, so their state is compared every frame and sent reliably.
        // Movement of single parts is sampled more slowly.
        public bool PartsChanged()
        {
            bool pose = Time.unscaledTime >= _nextPose;
            if (pose) _nextPose = Time.unscaledTime + PoseInterval;
            _changed.Clear();
            foreach (Part part in _parts)
            {
                if (part.Transform == null) continue;
                PoseFields fields = 0;
                if (Read(part) != part.State) fields |= PoseFields.State;
                if (pose && !part.Animated)
                {
                    bool root = part.Transform == Root;
                    if (!root && (part.Transform.localPosition - part.Position).sqrMagnitude > 1e-5f) fields |= PoseFields.Position;
                    if (Quaternion.Angle(part.Transform.localRotation, part.Rotation) > 0.5f) fields |= PoseFields.Rotation;
                    if ((part.Transform.localScale - part.Scale).sqrMagnitude > 1e-5f) fields |= PoseFields.Scale;
                }
                if (fields == 0) continue;
                part.Touched |= fields;
                Remember(part);
                _changed.Add((part, fields));
            }
            return _changed.Count > 0;
        }

        public void WriteChangedParts(NetWriter w) => WriteParts(w, _changed);

        // For a copy that was just made or found. Without a known beginning every part is described.
        public void WriteAllParts(NetWriter w, bool sinceSpawn)
        {
            var parts = new List<(Part, PoseFields)>();
            foreach (Part part in _parts)
            {
                if (part.Transform == null) continue;
                PoseFields fields = part.Touched;
                if (part.Colliders.Length > 0) fields |= PoseFields.State;
                // Some hide in the very moment they appear, before anybody watches them: unseen, high above the ground.
                if (part.Renderer != null)
                {
                    fields |= PoseFields.State;
                    if (!part.Animated && part.Transform != Root) fields |= PoseFields.Position | PoseFields.Scale;
                }
                if (!sinceSpawn)
                {
                    fields |= PoseFields.State;
                    if (!part.Animated) fields |= PoseFields.Rotation | PoseFields.Scale;
                    if (!part.Animated && part.Transform != Root) fields |= PoseFields.Position;
                }
                if (fields != 0) parts.Add((part, fields));
            }
            WriteParts(w, parts);
        }

        private static void WriteParts(NetWriter w, List<(Part Part, PoseFields Fields)> parts)
        {
            w.WriteUInt16((ushort)parts.Count);
            foreach (var (part, fields) in parts)
            {
                w.WriteUInt32(part.Key);
                w.WriteByte((byte)fields);
                if ((fields & PoseFields.State) != 0) w.WriteUInt16((ushort)part.State);
                if ((fields & PoseFields.Position) != 0) EncounterValues.Write(w, part.Position);
                if ((fields & PoseFields.Rotation) != 0) EncounterValues.Write(w, part.Rotation);
                if ((fields & PoseFields.Scale) != 0) EncounterValues.Write(w, part.Scale);
            }
        }

        // State and tracks travel together: a state change makes native animators pick an animation,
        // and the track the enemy really plays has to win.
        public bool AnimationChanged()
        {
            _restarted.Clear();
            foreach (Skeleton skeleton in _skeletons)
            {
                if (skeleton.Spine == null || skeleton.Spine.AnimationState == null || skeleton.Spine.skeleton == null) continue;
                int tracks = 0;
                for (int i = 0; i < MaxTracks; i++)
                {
                    TrackMemory now = Read(skeleton.Spine.AnimationState, i), before = skeleton.Tracks[i];
                    // Entries are pooled: a rewound one is a new playback.
                    if (now.Entry != before.Entry || now.Animation != before.Animation || now.Time < before.Time) tracks |= 1 << i;
                    skeleton.Tracks[i] = now;
                }
                Spine.Skeleton bones = skeleton.Spine.skeleton;
                if (tracks != 0 || bones.ScaleX != skeleton.ScaleX || Mathf.Abs(bones.A - skeleton.Alpha) > 0.04f ||
                    skeleton.Spine.timeScale != skeleton.TimeScale || (bones.Skin?.Name ?? string.Empty) != skeleton.Skin)
                    _restarted.Add((skeleton, tracks));
            }
            return _restarted.Count > 0 || (_state != null && _state.CURRENT_STATE != _lastState);
        }

        public void WriteChangedAnimation(NetWriter w) => WriteAnimation(w);

        public void WriteAllAnimation(NetWriter w)
        {
            _restarted.Clear();
            foreach (Skeleton skeleton in _skeletons)
            {
                if (skeleton.Spine == null || skeleton.Spine.AnimationState == null || skeleton.Spine.skeleton == null) continue;
                int tracks = 0;
                for (int i = 0; i < MaxTracks; i++)
                    if (Read(skeleton.Spine.AnimationState, i).Entry != null) tracks |= 1 << i;
                _restarted.Add((skeleton, tracks));
            }
            WriteAnimation(w);
        }

        private void WriteAnimation(NetWriter w)
        {
            if (_state != null) _lastState = _state.CURRENT_STATE;
            w.WriteInt32(_state != null ? (int)_lastState : 0);
            w.WriteUInt16((ushort)_restarted.Count);
            foreach (var (skeleton, tracks) in _restarted)
            {
                Remember(skeleton);
                w.WriteUInt32(skeleton.Key);
                w.WriteSingle(skeleton.ScaleX);
                w.WriteSingle(skeleton.Alpha);
                w.WriteSingle(skeleton.TimeScale);
                w.WriteString(skeleton.Skin);
                w.WriteByte((byte)tracks);
                for (int i = 0; i < MaxTracks; i++)
                {
                    if ((tracks & (1 << i)) == 0) continue;
                    TrackEntry entry = skeleton.Tracks[i].Entry;
                    w.WriteString(entry?.Animation?.Name ?? string.Empty);
                    if (entry?.Animation == null) continue;
                    w.WriteBool(entry.Loop);
                    w.WriteSingle(entry.TimeScale);
                    w.WriteSingle(entry.TrackTime);
                }
            }
        }

        // ---------------- CLIENT: APPLY ----------------

        public static void ReadParts(NetReader r, EncounterBody body)
        {
            int count = EncounterPackets.ReadCount(r, 5);
            for (int i = 0; i < count; i++)
            {
                uint key = r.ReadUInt32();
                PoseFields fields = (PoseFields)r.ReadByte();
                PartState state = (fields & PoseFields.State) != 0 ? (PartState)r.ReadUInt16() : 0;
                Vector3 position = (fields & PoseFields.Position) != 0 ? EncounterValues.ReadVector3(r) : default;
                Quaternion rotation = (fields & PoseFields.Rotation) != 0 ? EncounterValues.ReadQuaternion(r) : default;
                Vector3 scale = (fields & PoseFields.Scale) != 0 ? EncounterValues.ReadVector3(r) : default;
                if (body == null || !body._byKey.TryGetValue(key, out Part part) || part.Transform == null) continue;
                if ((fields & PoseFields.Position) != 0) part.Transform.localPosition = position;
                if ((fields & PoseFields.Rotation) != 0) part.Transform.localRotation = rotation;
                if ((fields & PoseFields.Scale) != 0) part.Transform.localScale = scale;
                if ((fields & PoseFields.State) == 0) continue;
                part.State = state;
                Apply(part, body.Root);
            }
        }

        private static void Apply(Part part, Transform root)
        {
            PartState state = part.State;
            if (part.Renderer != null) part.Renderer.enabled = (state & PartState.Visible) != 0;
            if (part.Ghost != null) part.Ghost.ghostingEnabled = (state & PartState.Ghosting) != 0;
            for (int i = 0; i < part.Colliders.Length && i < MaxColliders; i++)
                if (part.Colliders[i] != null) part.Colliders[i].enabled = ((int)state & ((int)PartState.FirstCollider << i)) != 0;
            // The root is switched by the vitals, together with the spawn portal.
            GameObject go = part.Transform.gameObject;
            bool active = (state & PartState.Active) != 0;
            if (part.Transform != root && go.activeSelf != active) go.SetActive(active);
            if (part.Particles == null) return;
            bool emitting = (state & PartState.Emitting) != 0;
            if (emitting == part.Particles.isEmitting) return;
            if (emitting) part.Particles.Play(false);
            else part.Particles.Stop(false);
        }

        // A repeated hit ran native code on the copy. Put every switch back to what the host last said.
        public void Reapply()
        {
            foreach (Part part in _parts)
                if (part.Transform != null && Read(part) != part.State) Apply(part, Root);
        }

        public static void ReadAnimation(NetReader r, EncounterBody body, bool joining)
        {
            StateMachine.State state = (StateMachine.State)r.ReadInt32();
            if (body?._state != null && body._state.CURRENT_STATE != state) body._state.CURRENT_STATE = state;

            int count = EncounterPackets.ReadCount(r, 21);
            for (int i = 0; i < count; i++)
            {
                uint key = r.ReadUInt32();
                float scaleX = r.ReadSingle();
                float alpha = r.ReadSingle();
                float timeScale = r.ReadSingle();
                string skin = r.ReadString();
                byte tracks = r.ReadByte();
                Skeleton skeleton = body?._skeletons.Find(s => s.Key == key);
                Spine.Skeleton bones = skeleton?.Spine != null ? skeleton.Spine.skeleton : null;
                if (bones != null)
                {
                    bones.ScaleX = scaleX;
                    bones.A = alpha;
                    skeleton.Spine.timeScale = timeScale;
                    if (skin.Length > 0 && bones.Skin?.Name != skin && bones.Data.FindSkin(skin) != null)
                    {
                        bones.SetSkin(skin);
                        bones.SetSlotsToSetupPose();
                    }
                }
                for (int track = 0; track < MaxTracks; track++)
                {
                    if ((tracks & (1 << track)) == 0) continue;
                    string animation = r.ReadString();
                    bool loop = false;
                    float speed = 1f, time = 0f;
                    if (animation.Length > 0)
                    {
                        loop = r.ReadBool();
                        speed = r.ReadSingle();
                        time = r.ReadSingle();
                    }
                    if (bones != null) Play(skeleton.Spine, track, animation, loop, speed, time, joining);
                }
            }
        }

        private static void Play(SkeletonAnimation spine, int track, string animation, bool loop, float speed, float time, bool joining)
        {
            AnimationState state = spine.AnimationState;
            TrackEntry current = track < state.Tracks.Count ? state.GetCurrent(track) : null;
            if (animation.Length == 0)
            {
                if (current != null) state.SetEmptyAnimation(track, 0.1f);
                return;
            }
            if (spine.skeleton.Data.FindAnimation(animation) == null) return;
            // The state change or the repeated hit has just started the same animation here.
            if (current != null && current.Animation != null && current.Animation.Name == animation && current.TrackTime < 0.25f && !joining)
            {
                current.Loop = loop;
                current.TimeScale = speed;
                return;
            }
            TrackEntry entry = state.SetAnimation(track, animation, loop);
            entry.TimeScale = speed;
            if (joining) entry.TrackTime = time;
        }
    }
}
