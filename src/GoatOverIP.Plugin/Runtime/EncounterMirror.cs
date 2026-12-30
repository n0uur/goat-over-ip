using System;
using CotL.Projectiles;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using FMOD.Studio;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Repeats on the client what the host's enemy brains do to the world: the projectiles, bombs, traps, beams and
    // effects they create, and the native methods they call on them. A weapon flies by its own native code on both
    // machines, so each player dodges what is on their own screen.
    internal sealed class EncounterMirror
    {
        private enum Message : byte
        {
            Object = 1,
            Pose = 2,
            Vanish = 3,
            Call = 4,
            Retune = 5,
            LoopStart = 6,
            LoopStop = 7
        }

        private const float SampleInterval = 0.05f;
        // The client's copy started later; it may still reach its own target after the host's copy ended.
        private const float VanishGrace = 1f;

        private sealed class Entry
        {
            public int Id;
            public GameObject Object;
            public GameObject Source;
            public string Prefab;
            // Moves by its own native code. Everything else is only shown where the host has it.
            public bool Simulated;
            public bool Sent;
            public Projectile Projectile;
            public SpriteRenderer Sprite;

            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            public Color Tint;
            public bool Active;
            public Tuning Tuning;
            public float VanishAt;
        }

        private struct Tuning
        {
            public float Speed, Angle, Acceleration, Deceleration, SpeedMultiplier, AngleIncrement, LifeTime, TurningSpeed;
            public bool Homing;

            public static Tuning Of(Projectile p) => new Tuning
            {
                Speed = p.Speed, Angle = p.Angle, Acceleration = p.Acceleration, Deceleration = p.Deceleration,
                SpeedMultiplier = p.SpeedMultiplier, AngleIncrement = p.AngleIncrement, LifeTime = p.LifeTime,
                TurningSpeed = p.turningSpeed, Homing = p.homeInOnTarget
            };
        }

        // Weapons that live on their own once created and started.
        private static readonly HashSet<Type> WeaponTypes = new HashSet<Type>
        {
            typeof(Projectile), typeof(ProjectileCircleBase), typeof(ProjectileLine), typeof(ProjectileCross),
            typeof(ProjectileVerticalSlash), typeof(ProjectileYngya), typeof(GrenadeBullet), typeof(MortarBomb),
            typeof(KnockableMortarBomb), typeof(EnemyBomb), typeof(Bomb), typeof(TrapBomb), typeof(IcicleControl),
            typeof(TrapRockFall), typeof(TrapSpikes), typeof(TrapSpikesSpawnOthers), typeof(TrapPoison), typeof(TrapLava),
            typeof(TrapGoop), typeof(TrapFleshBall), typeof(TrapRopeChainHook), typeof(LightningStrikeAttack),
            typeof(LightningRingExplosion), typeof(LightningBossOrbSpinner), typeof(Explosion), typeof(ArrowBeam),
            typeof(ArrowLightningBeam), typeof(ChainHook), typeof(ThrownAxe_Enemy), typeof(ExecutionerAxe),
            typeof(EnemyOoglerBell), typeof(BruteRock), typeof(Tentacle), typeof(TennisBall), typeof(BarrierEnemy)
        };

        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;
        private readonly Func<uint> _room;
        private EncounterValues _values;

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        // By GameObject instance id.
        private readonly Dictionary<int, Entry> _byObject = new Dictionary<int, Entry>();
        private readonly List<Entry> _unsent = new List<Entry>();
        private readonly List<Entry> _scratch = new List<Entry>();
        private int _nextId;
        private float _nextSample;

        private readonly Dictionary<IntPtr, int> _hostLoops = new Dictionary<IntPtr, int>();
        private readonly Dictionary<int, EventInstance> _clientLoops = new Dictionary<int, EventInstance>();
        private int _nextLoop;

        private readonly Dictionary<int, (int Method, int Value)> _lastFlash = new Dictionary<int, (int, int)>();

        public EncounterMirror(Action<byte[], DeliveryMode> send, FileLogger log, Func<uint> room)
        {
            _send = send;
            _log = log;
            _room = room;
        }

        public void Use(EncounterValues values) => _values = values;

        // The partner is in this room and listens. Set by the service every frame.
        public bool Open { get; set; }

        public static bool IsWeapon(Type type)
        {
            for (Type t = type; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                if (WeaponTypes.Contains(t)) return true;
            return false;
        }

        // Bullets and bombs carry a Health to be parried with. They are not enemies.
        public static bool IsPartOfWeapon(Component component)
        {
            for (Transform node = component.transform; node != null; node = node.parent)
                foreach (MonoBehaviour behaviour in node.GetComponents<MonoBehaviour>())
                    if (behaviour != null && !(behaviour is UnitObject) && IsWeapon(behaviour.GetType())) return true;
            return false;
        }

        public void Clear()
        {
            _entries.Clear();
            _byObject.Clear();
            _unsent.Clear();
            _hostLoops.Clear();
            _lastFlash.Clear();
            foreach (EventInstance loop in _clientLoops.Values) AudioManager.Instance?.StopLoop(loop);
            _clientLoops.Clear();
        }

        public bool TryFind(Transform node, out int id, out Transform root)
        {
            for (Transform current = node; current != null; current = current.parent)
            {
                if (!_byObject.TryGetValue(current.gameObject.GetInstanceID(), out Entry entry)) continue;
                id = entry.Id;
                root = current;
                return true;
            }
            id = 0;
            root = null;
            return false;
        }

        public Transform Find(int id) =>
            _entries.TryGetValue(id, out Entry entry) && entry.Object != null ? entry.Object.transform : null;

        // Only the host's own hit test can hurt with these, because the client's copy has no logic of its own.
        public bool IsOnlyShown(GameObject attacker) =>
            attacker != null && TryFind(attacker.transform, out int id, out _) && !_entries[id].Simulated;

        private static bool IsPooled(GameObject go) => go.transform.parent != null && go.transform.parent == ObjectPool.instance.transform;

        // ---------------- HOST: OBJECTS ----------------

        private readonly Dictionary<int, bool?> _kinds = new Dictionary<int, bool?>();

        // True: simulated, false: only shown, null: replicated by someone else or not worth it.
        private bool? KindOf(GameObject source)
        {
            int key = source.GetInstanceID();
            if (_kinds.TryGetValue(key, out bool? kind)) return kind;
            bool ignored = source.transform is RectTransform || source.GetComponent<EnemySpawner>() != null ||
                source.GetComponentInChildren<PickUp>(true) != null || source.GetComponentInChildren<BlackSoul>(true) != null ||
                source.GetComponentInChildren<Interaction>(true) != null || source.GetComponentInChildren<Follower>(true) != null ||
                source.GetComponent<HPBar>() != null || source.GetComponent<ModifierIcon>() != null ||
                source.GetComponentInChildren<PlayerFarming>(true) != null;
            if (ignored) kind = null;
            else kind = Array.Exists(source.GetComponents<MonoBehaviour>(), b => b != null && IsWeapon(b.GetType()));
            _kinds[key] = kind;
            return kind;
        }

        // An enemy brain created something through ObjectPool, Instantiate or Addressables.
        public void OnCreated(UnityEngine.Object original, UnityEngine.Object clone)
        {
            if (!Open || !EncounterContext.BrainRunning) return;
            GameObject go = AsGameObject(clone), source = AsGameObject(original);
            if (go == null || source == null) return;
            int key = go.GetInstanceID();
            if (_byObject.TryGetValue(key, out Entry known))
            {
                if (!known.Sent) return;
                // The pool handed out the same object for a new purpose.
                Vanish(known);
            }
            bool? simulated = KindOf(source);
            if (simulated == null) return;
            Add(new Entry { Object = go, Source = source, Prefab = EncounterValues.PlainName(source.name), Simulated = simulated.Value });
        }

        private static GameObject AsGameObject(UnityEngine.Object value) =>
            value is GameObject go ? go : value is Component component && component != null ? component.gameObject : null;

        private Entry Add(Entry entry)
        {
            entry.Id = ++_nextId;
            _entries.Add(entry.Id, entry);
            _byObject[entry.Object.GetInstanceID()] = entry;
            _unsent.Add(entry);
            return entry;
        }

        private void Remove(Entry entry)
        {
            _entries.Remove(entry.Id);
            if (!ReferenceEquals(entry.Object, null)) _byObject.Remove(entry.Object.GetInstanceID());
        }

        // Enemies place and configure what they create during the same frame, so it is described at the end of it,
        // or right before the first method call on it.
        private void SendUnsent()
        {
            if (_unsent.Count == 0) return;
            _scratch.Clear();
            _scratch.AddRange(_unsent);
            _unsent.Clear();
            foreach (Entry entry in _scratch) Send(entry);
        }

        private void Send(Entry entry)
        {
            entry.Sent = true;
            GameObject go = entry.Object;
            if (go == null || IsPooled(go))
            {
                Remove(entry);
                return;
            }
            Health health = go.GetComponent<Health>();
            if (health != null && health.team == Health.Team.Team2 && !(entry.Simulated && go.GetComponent<UnitObject>() == null))
            {
                // An enemy: the registry announces it.
                Remove(entry);
                return;
            }
            entry.Projectile = go.GetComponent<Projectile>();
            entry.Sprite = go.GetComponentInChildren<SpriteRenderer>(true);
            Remember(entry);
            NetWriter w = Begin(Message.Object, 160);
            w.WriteInt32(entry.Id);
            w.WriteString(entry.Prefab);
            w.WriteBool(entry.Simulated);
            _values.WriteReference(w, go.transform.parent);
            EncounterValues.Write(w, entry.Position);
            EncounterValues.Write(w, entry.Rotation);
            EncounterValues.Write(w, entry.Scale);
            w.WriteBool(entry.Active);
            if (entry.Simulated) WriteFields(w, go, entry.Source);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private NetWriter Begin(Message message, int size)
        {
            NetWriter w = new NetWriter(PacketType.ProjectileSpawn, size);
            w.WriteUInt32(_room());
            w.WriteByte((byte)message);
            return w;
        }

        private static void Remember(Entry entry)
        {
            Transform t = entry.Object.transform;
            entry.Position = t.position;
            entry.Rotation = t.rotation;
            entry.Scale = t.localScale;
            entry.Active = entry.Object.activeSelf;
            if (entry.Sprite != null) entry.Tint = entry.Sprite.color;
            if (entry.Projectile != null) entry.Tuning = Tuning.Of(entry.Projectile);
        }

        private void Vanish(Entry entry)
        {
            Remove(entry);
            if (!entry.Sent) return;
            NetWriter w = Begin(Message.Vanish, 12);
            w.WriteInt32(entry.Id);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        // The partner entered the running fight. Objects that need their start call replayed are short-lived and skipped.
        public void ResendAll()
        {
            SendUnsent();
            _scratch.Clear();
            foreach (Entry entry in _entries.Values)
                if (entry.Object != null && (!entry.Simulated || entry.Projectile != null || entry.Object.GetComponent<TrapLava>() != null))
                    _scratch.Add(entry);
            foreach (Entry entry in _scratch) Send(entry);
        }

        public void HostTick()
        {
            if (!Open)
            {
                if (_entries.Count > 0) Clear();
                return;
            }
            SendUnsent();
            if (Time.unscaledTime < _nextSample) return;
            float elapsed = Time.unscaledTime - _nextSample + SampleInterval;
            _nextSample = Time.unscaledTime + SampleInterval;
            _scratch.Clear();
            foreach (Entry entry in _entries.Values) _scratch.Add(entry);
            foreach (Entry entry in _scratch)
            {
                if (entry.Object == null || IsPooled(entry.Object))
                {
                    Vanish(entry);
                    continue;
                }
                if (!entry.Simulated) SendPoseIfMoved(entry);
                else if (entry.Object.activeSelf && !entry.Active) SendPose(entry);
                else if (entry.Projectile != null) RetuneIfChanged(entry, elapsed);
            }
        }

        private void SendPoseIfMoved(Entry entry)
        {
            Transform t = entry.Object.transform;
            if (entry.Active == entry.Object.activeSelf && (t.position - entry.Position).sqrMagnitude < 1e-5f &&
                Quaternion.Angle(t.rotation, entry.Rotation) < 0.5f && (t.localScale - entry.Scale).sqrMagnitude < 1e-5f &&
                (entry.Sprite == null || entry.Sprite.color == entry.Tint)) return;
            SendPose(entry);
        }

        private void SendPose(Entry entry)
        {
            Remember(entry);
            NetWriter w = Begin(Message.Pose, 72);
            w.WriteInt32(entry.Id);
            EncounterValues.Write(w, entry.Position);
            EncounterValues.Write(w, entry.Rotation);
            EncounterValues.Write(w, entry.Scale);
            w.WriteBool(entry.Active);
            w.WriteBool(entry.Sprite != null);
            if (entry.Sprite != null)
            {
                w.WriteSingle(entry.Tint.r);
                w.WriteSingle(entry.Tint.g);
                w.WriteSingle(entry.Tint.b);
                w.WriteSingle(entry.Tint.a);
            }
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        // Boss patterns stop, turn or release their bullets in flight. A bullet's own motion is not a change.
        private void RetuneIfChanged(Entry entry, float elapsed)
        {
            Tuning before = entry.Tuning, now = Tuning.Of(entry.Projectile);
            entry.Tuning = now;
            bool pulses = entry.Projectile.PulseMove;
            bool steers = now.Homing || entry.Projectile.temporaryHomeInOnTarget || now.AngleIncrement != 0f ||
                entry.Projectile.AllowedBounces > 0 || entry.Projectile.KnockedBack;
            float expected = before.Speed + (before.Acceleration - before.Deceleration) * elapsed;
            bool changed = now.SpeedMultiplier != before.SpeedMultiplier || now.AngleIncrement != before.AngleIncrement ||
                now.LifeTime != before.LifeTime || now.TurningSpeed != before.TurningSpeed || now.Homing != before.Homing ||
                (!pulses && (now.Acceleration != before.Acceleration || now.Deceleration != before.Deceleration ||
                    Mathf.Abs(now.Speed - expected) > 0.5f + Mathf.Abs(now.Acceleration - now.Deceleration) * SampleInterval)) ||
                (!steers && Mathf.Abs(Mathf.DeltaAngle(now.Angle, before.Angle)) > 1f);
            if (!changed || entry.Projectile.KnockedBack) return;
            NetWriter w = Begin(Message.Retune, 60);
            w.WriteInt32(entry.Id);
            EncounterValues.Write(w, entry.Object.transform.position);
            w.WriteSingle(now.Speed);
            w.WriteSingle(now.Angle);
            w.WriteSingle(now.Acceleration);
            w.WriteSingle(now.Deceleration);
            w.WriteSingle(now.SpeedMultiplier);
            w.WriteSingle(now.AngleIncrement);
            w.WriteSingle(now.LifeTime);
            w.WriteSingle(now.TurningSpeed);
            w.WriteBool(now.Homing);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        // ---------------- CONFIGURATION FIELDS ----------------

        private static readonly Dictionary<Type, FieldInfo[]> Settings = new Dictionary<Type, FieldInfo[]>();

        // What other classes can set on a weapon: public fields and properties with a public setter.
        private static FieldInfo[] SettingsOf(Type type)
        {
            if (Settings.TryGetValue(type, out FieldInfo[] known)) return known;
            var fields = new List<FieldInfo>();
            for (Type t = type; t != null && t.Assembly == typeof(Projectile).Assembly; t = t.BaseType)
            {
                foreach (FieldInfo field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (!field.IsInitOnly && IsSetting(field.Name, field.FieldType)) fields.Add(field);
                foreach (PropertyInfo property in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (property.GetSetMethod() == null || !IsSetting(property.Name, property.PropertyType)) continue;
                    FieldInfo backing = AccessTools.DeclaredField(t, $"<{property.Name}>k__BackingField");
                    if (backing != null) fields.Add(backing);
                }
            }
            fields.Sort((a, b) =>
            {
                int order = string.CompareOrdinal(a.DeclaringType.FullName, b.DeclaringType.FullName);
                return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
            });
            return Settings[type] = fields.ToArray();
        }

        private static bool IsSetting(string name, Type type)
        {
            // Local clock readings mean nothing on the other machine.
            if (name.IndexOf("timestamp", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            Type element = type.IsArray ? type.GetElementType()
                : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : type;
            if (typeof(UnityEngine.Object).IsAssignableFrom(element) && element != typeof(GameObject) &&
                !typeof(Component).IsAssignableFrom(element)) return false;
            return EncounterValues.Supports(type);
        }

        private static bool Belongs(object value, Transform root)
        {
            GameObject go = AsGameObject(value as UnityEngine.Object);
            return go != null && go.scene.IsValid() && go.transform.IsChildOf(root);
        }

        private static bool IsConfigured(object value, object standard, Transform root)
        {
            if (value is UnityEngine.Object reference)
                return reference != null && !Belongs(reference, root) && !ReferenceEquals(value, standard);
            if (!(value is string) && value is IList list)
            {
                if (list.Count == 0 || list.Count > 64) return false;
                foreach (object item in list)
                    if (item is UnityEngine.Object && Belongs(item, root)) return false;
                return !(standard is IList other) || other.Count != list.Count || !Equals(list[0], other[0]);
            }
            return !(value is AnimationCurve) && !Equals(value, standard);
        }

        private void WriteFields(NetWriter w, GameObject go, GameObject source)
        {
            var changed = new List<(byte Component, ushort Field, FieldInfo Info, object Value)>();
            MonoBehaviour[] components = go.GetComponents<MonoBehaviour>();
            for (int c = 0; c < components.Length; c++)
            {
                if (components[c] == null || !IsWeapon(components[c].GetType())) continue;
                Component standard = source != null ? source.GetComponent(components[c].GetType()) : null;
                FieldInfo[] fields = SettingsOf(components[c].GetType());
                for (int f = 0; f < fields.Length; f++)
                {
                    object value = fields[f].GetValue(components[c]);
                    if (value != null && IsConfigured(value, standard != null ? fields[f].GetValue(standard) : null, go.transform))
                        changed.Add(((byte)c, (ushort)f, fields[f], value));
                }
            }
            w.WriteUInt16((ushort)changed.Count);
            foreach (var (component, field, info, value) in changed)
            {
                w.WriteByte(component);
                w.WriteUInt16(field);
                // Length-prefixed, so one unknown component does not shift the rest.
                NetWriter content = new NetWriter(32);
                _values.WriteValue(content, info.FieldType, value);
                w.WriteBytes(content.ToArray());
            }
        }

        private void ReadFields(NetReader r, GameObject go)
        {
            int count = EncounterPackets.ReadCount(r, 7);
            MonoBehaviour[] components = go.GetComponents<MonoBehaviour>();
            for (int i = 0; i < count; i++)
            {
                int component = r.ReadByte();
                int index = r.ReadUInt16();
                byte[] content = r.ReadBytes();
                if (component >= components.Length || components[component] == null || !IsWeapon(components[component].GetType())) continue;
                FieldInfo[] fields = SettingsOf(components[component].GetType());
                if (index >= fields.Length) continue;
                object value = _values.ReadValue(new NetReader(content), fields[index].FieldType);
                fields[index].SetValue(components[component], value);
            }
        }

        // ---------------- HOST: METHOD CALLS ----------------

        // Called from the patches on native combat methods. True when the client repeats the call, which includes
        // everything below it.
        public bool OnCall(MethodBase method, object instance, object[] args, out int resultId)
        {
            resultId = 0;
            if (!Open || !EncounterContext.BrainRunning || !EncounterCalls.TryIndex(method, out ushort index)) return false;
            if (instance is SimpleSpineFlash flash && IsRepeatedFlash(flash, index, args)) return true;
            // The target and the arguments have to exist there first.
            SendUnsent();
            NetWriter w = Begin(Message.Call, 96);
            w.WriteUInt16(index);
            EncounterValues.Write(w, UnityEngine.Random.state);
            if (!method.IsStatic && !EncounterCalls.IsSingleton(method.DeclaringType)) _values.WriteReference(w, (Component)instance);
            if (EncounterCalls.CreatesObject(method)) resultId = ++_nextId;
            w.WriteInt32(resultId);
            ParameterInfo[] parameters = EncounterCalls.ParametersOf(method);
            for (int i = 0; i < parameters.Length; i++)
            {
                Type type = parameters[i].ParameterType;
                if (EncounterValues.Supports(type)) _values.WriteValue(w, type, args[i]);
            }
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
            return true;
        }

        // The object a repeated factory made here, under the id the client's copy got.
        public void OnCallResult(int resultId, UnityEngine.Object result)
        {
            GameObject go = AsGameObject(result);
            if (resultId == 0 || go == null || !Open) return;
            if (_byObject.TryGetValue(go.GetInstanceID(), out Entry old)) Remove(old);
            Entry entry = new Entry { Id = resultId, Object = go, Simulated = true, Sent = true };
            Remember(entry);
            _entries[resultId] = entry;
            _byObject[go.GetInstanceID()] = entry;
        }

        // Telegraphs are painted every frame. Only visible steps travel.
        private bool IsRepeatedFlash(SimpleSpineFlash flash, int method, object[] args)
        {
            int value = 0;
            foreach (object arg in args)
                value = value * 31 + (arg is float f ? Mathf.RoundToInt(f * 8f) : arg is bool b ? (b ? 1 : 0) : arg.GetHashCode());
            int key = flash.GetInstanceID();
            if (_lastFlash.TryGetValue(key, out var last) && last.Method == method && last.Value == value &&
                EncounterCalls.IsContinuousFlash(method)) return true;
            _lastFlash[key] = (method, value);
            return false;
        }

        // ---------------- HOST: SOUND LOOPS ----------------

        public void OnLoopCreated(string sound, GameObject source, bool playing, EventInstance instance)
        {
            if (!Open || !EncounterContext.BrainRunning || string.IsNullOrEmpty(sound)) return;
            int id = ++_nextLoop;
            _hostLoops[instance.handle] = id;
            NetWriter w = Begin(Message.LoopStart, 96);
            w.WriteInt32(id);
            w.WriteString(sound);
            w.WriteBool(playing);
            _values.WriteReference(w, source);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        public void OnLoopStopped(EventInstance instance)
        {
            if (_hostLoops.Count == 0 || !_hostLoops.TryGetValue(instance.handle, out int id)) return;
            _hostLoops.Remove(instance.handle);
            if (!Open) return;
            NetWriter w = Begin(Message.LoopStop, 12);
            w.WriteInt32(id);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        // ---------------- CLIENT ----------------

        // The room was already checked.
        public void Handle(NetReader r)
        {
            using (EncounterContext.Apply())
            {
                switch ((Message)r.ReadByte())
                {
                    case Message.Object: Create(r); break;
                    case Message.Pose: ApplyPose(r); break;
                    case Message.Vanish:
                        if (_entries.TryGetValue(r.ReadInt32(), out Entry gone))
                        {
                            if (gone.Simulated) gone.VanishAt = Time.unscaledTime + VanishGrace;
                            else Discard(gone);
                        }
                        break;
                    case Message.Call: Repeat(r); break;
                    case Message.Retune: ApplyRetune(r); break;
                    case Message.LoopStart:
                    {
                        int id = r.ReadInt32();
                        string sound = r.ReadString();
                        bool playing = r.ReadBool();
                        GameObject source = (GameObject)_values.ReadReference(r, typeof(GameObject));
                        _clientLoops[id] = source != null
                            ? AudioManager.Instance.CreateLoop(sound, source, playing)
                            : AudioManager.Instance.CreateLoop(sound, playing);
                        break;
                    }
                    case Message.LoopStop:
                    {
                        int id = r.ReadInt32();
                        if (!_clientLoops.TryGetValue(id, out EventInstance loop)) break;
                        AudioManager.Instance.StopLoop(loop);
                        _clientLoops.Remove(id);
                        break;
                    }
                }
            }
        }

        private void Register(int id, GameObject go, bool simulated)
        {
            if (_byObject.TryGetValue(go.GetInstanceID(), out Entry old)) Remove(old);
            Entry entry = new Entry { Id = id, Object = go, Simulated = simulated, Sprite = go.GetComponentInChildren<SpriteRenderer>(true) };
            _entries[id] = entry;
            _byObject[go.GetInstanceID()] = entry;
        }

        private void Create(NetReader r)
        {
            int id = r.ReadInt32();
            string name = r.ReadString();
            bool simulated = r.ReadBool();
            Transform parent = _values.ReadReference(r, typeof(Transform)) as Transform;
            Vector3 position = EncounterValues.ReadVector3(r);
            Quaternion rotation = EncounterValues.ReadQuaternion(r);
            Vector3 scale = EncounterValues.ReadVector3(r);
            bool active = r.ReadBool();
            if (_entries.ContainsKey(id)) return;
            GameObject prefab = EncounterPrefabs.Find(name);
            if (prefab == null)
            {
                _log.Warn($"[ENCOUNTER] No prefab '{name}' to show the host's object.");
                return;
            }
            GameObject go = ObjectPool.Spawn(prefab, parent != null ? parent : EncounterValues.RoomRoot, Vector3.zero, Quaternion.identity);
            go.transform.SetPositionAndRotation(position, rotation);
            go.transform.localScale = scale;
            if (simulated) ReadFields(r, go);
            if (go.activeSelf != active) go.SetActive(active);
            Register(id, go, simulated);
        }

        private void ApplyPose(NetReader r)
        {
            int id = r.ReadInt32();
            Vector3 position = EncounterValues.ReadVector3(r);
            Quaternion rotation = EncounterValues.ReadQuaternion(r);
            Vector3 scale = EncounterValues.ReadVector3(r);
            bool active = r.ReadBool();
            Color? tint = r.ReadBool() ? new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()) : (Color?)null;
            if (!_entries.TryGetValue(id, out Entry entry) || entry.Object == null) return;
            entry.Object.transform.SetPositionAndRotation(position, rotation);
            entry.Object.transform.localScale = scale;
            if (tint.HasValue && entry.Sprite != null) entry.Sprite.color = tint.Value;
            if (entry.Object.activeSelf != active) entry.Object.SetActive(active);
        }

        private void ApplyRetune(NetReader r)
        {
            int id = r.ReadInt32();
            Vector3 position = EncounterValues.ReadVector3(r);
            float speed = r.ReadSingle(), angle = r.ReadSingle(), acceleration = r.ReadSingle(), deceleration = r.ReadSingle();
            float multiplier = r.ReadSingle(), increment = r.ReadSingle(), life = r.ReadSingle(), turning = r.ReadSingle();
            bool homing = r.ReadBool();
            Projectile projectile = Find(id)?.GetComponent<Projectile>();
            // A bullet this player already sent back is on its own.
            if (projectile == null || projectile.KnockedBack) return;
            projectile.transform.position = position;
            projectile.Speed = speed;
            projectile.Angle = angle;
            projectile.Acceleration = acceleration;
            projectile.Deceleration = deceleration;
            projectile.SpeedMultiplier = multiplier;
            projectile.AngleIncrement = increment;
            projectile.LifeTime = life;
            projectile.turningSpeed = turning;
            projectile.homeInOnTarget = homing;
        }

        private void Repeat(NetReader r)
        {
            MethodInfo method = EncounterCalls.At(r.ReadUInt16());
            UnityEngine.Random.State random = EncounterValues.ReadRandom(r);
            if (method == null) return;
            object target = null;
            bool instance = !method.IsStatic;
            if (instance)
                target = EncounterCalls.IsSingleton(method.DeclaringType)
                    ? EncounterCalls.SingletonOf(method.DeclaringType)
                    : _values.ReadReference(r, method.DeclaringType);
            int resultId = r.ReadInt32();
            ParameterInfo[] parameters = EncounterCalls.ParametersOf(method);
            object[] args = new object[parameters.Length];
            for (int i = 0; i < args.Length; i++)
            {
                Type type = parameters[i].ParameterType;
                if (EncounterValues.Supports(type)) args[i] = _values.ReadValue(r, type);
                else if (type.IsValueType) args[i] = Activator.CreateInstance(type);
                if (args[i] == null && type.IsArray) args[i] = Array.CreateInstance(type.GetElementType(), 0);
            }
            if (instance && (target == null || target is UnityEngine.Object unity && unity == null)) return;

            UnityEngine.Random.State before = UnityEngine.Random.state;
            UnityEngine.Random.state = random;
            try
            {
                object result = method.Invoke(target, args);
                GameObject go = resultId != 0 ? AsGameObject(result as UnityEngine.Object) : null;
                if (go != null) Register(resultId, go, true);
            }
            catch (TargetInvocationException ex)
            {
                _log.Warn($"[ENCOUNTER] Repeating {method.DeclaringType.Name}.{method.Name} failed: {ex.InnerException}");
            }
            finally
            {
                UnityEngine.Random.state = before;
            }
        }

        private void Discard(Entry entry)
        {
            Remove(entry);
            if (entry.Object != null && !IsPooled(entry.Object)) ObjectPool.Recycle(entry.Object);
        }

        public void ClientTick()
        {
            if (_entries.Count == 0) return;
            _scratch.Clear();
            foreach (Entry entry in _entries.Values) _scratch.Add(entry);
            foreach (Entry entry in _scratch)
            {
                // Back in the pool: the next user of this object is somebody else.
                if (entry.Object == null || IsPooled(entry.Object)) Remove(entry);
                else if (entry.VanishAt > 0f && Time.unscaledTime >= entry.VanishAt)
                {
                    // Reflected bullets belong to the player who hit them until they land.
                    Projectile projectile = entry.Object.GetComponent<Projectile>();
                    if (projectile == null || !projectile.KnockedBack) Discard(entry);
                }
            }
        }
    }
}
