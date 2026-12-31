using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    // Enemy spawns, summons, despawns, boss phases and wave progress.
    // The host is the only one whose enemies think. The client keeps native copies of them whose brains are switched
    // off, and shows what the host's do: hitboxes, animations, weapons, status effects and deaths.
    public sealed class EncounterSyncService
    {
        private const float RequestInterval = 2f;
        private const float BindDistance = 4f;
        // An enemy this machine made on its own and the host never announced.
        private const float StrayLifetime = 3f;
        // How much longer than on the host a body may lie around here, in game time.
        private const float CorpseGrace = 3f;

        internal sealed class Enemy
        {
            public int Id;
            public Health Health;
            public UnitObject Unit;
            public Transform Root;
            public EncounterBody Body;
            public EnemyVitals Vitals;
            public string Name;
            public string Path;
            public bool FromSpawner;
            // Host: observed since it appeared.
            public bool SinceSpawn;
            // Client.
            public Vector3 Target;
        }

        private static readonly AccessTools.FieldRef<UnitObject, EnemyModifier> ModifierOf =
            AccessTools.FieldRefAccess<UnitObject, EnemyModifier>("modifier");
        private static readonly AccessTools.FieldRef<EnemyRoundsBase, Action> RoundsCallback =
            AccessTools.FieldRefAccess<EnemyRoundsBase, Action>("actionCallback");
        private static readonly AccessTools.FieldRef<EnemyRounds, int> WaveIndex =
            AccessTools.FieldRefAccess<EnemyRounds, int>("currentRound");
        private static readonly AccessTools.FieldRef<EnemyRoundsRandom, int> RandomWaveIndex =
            AccessTools.FieldRefAccess<EnemyRoundsRandom, int>("roundIndex");
        private static readonly AccessTools.FieldRef<EnemyRoundsRandom, List<UnitObject>> StartingEnemies =
            AccessTools.FieldRefAccess<EnemyRoundsRandom, List<UnitObject>>("startingEnemies");
        private static readonly MethodInfo SetRoundsCompleted = AccessTools.PropertySetter(typeof(EnemyRoundsBase), nameof(EnemyRoundsBase.Completed));

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;
        private readonly EncounterMirror _mirror;
        private readonly EncounterValues _values;

        private readonly Dictionary<int, Enemy> _enemies = new Dictionary<int, Enemy>();
        // By Health instance id.
        private readonly Dictionary<int, Enemy> _byHealth = new Dictionary<int, Enemy>();
        // Copies and enemies that died: their native death routines run by themselves on both machines.
        private readonly HashSet<int> _dead = new HashSet<int>();
        private readonly Dictionary<int, bool> _weapons = new Dictionary<int, bool>();
        private readonly List<Enemy> _scratch = new List<Enemy>();
        private readonly List<Health> _healths = new List<Health>();

        private EncounterScope _scope;
        private uint _room;
        private bool _roomReady;

        // Host.
        private int _nextId;
        private uint _nextHit;
        private uint _motionSequence;
        private EncounterScope? _partnerScope;
        private bool _partnerListening;
        private readonly KillCredits _credits = new KillCredits();
        private readonly List<EnemyMotion> _motion = new List<EnemyMotion>();
        // Enemies whose death the partner was told about, until their bodies are gone.
        private readonly Dictionary<int, Health> _bodies = new Dictionary<int, Health>();
        private readonly List<int> _lostBodies = new List<int>();
        private (string Path, int Round, int Total, bool Completed)? _lastRound;
        // The running room's MiniBossManager or OtherMinibossManager.
        private MonoBehaviour _bossManager;
        private int _lastTick = -10;
        private bool _continuous;
        private bool _fromStart;
        private bool _surveyed;

        // Client.
        private readonly EnemyLedger _ledger = new EnemyLedger();
        private readonly CorpseWatch _corpses = new CorpseWatch(CorpseGrace);
        private readonly Dictionary<int, Health> _corpseHealth = new Dictionary<int, Health>();
        private readonly Dictionary<string, RoundProgress> _rounds = new Dictionary<string, RoundProgress>();
        private readonly Dictionary<int, float> _strays = new Dictionary<int, float>();
        // Enemies this machine's own scripts sent through a spawn portal. They are inactive until it opens.
        private readonly List<GameObject> _awaited = new List<GameObject>();
        private float _nextRequest;
        private float _nextSweep;

        // Skeletons of living enemies. Read by Spine's worker threads, so it is replaced and never changed.
        private static volatile HashSet<Spine.AnimationState> _skeletons = new HashSet<Spine.AnimationState>();
        private static volatile bool _brainsAreHere;
        private static int _mainThread;

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;

        internal EncounterMirror Mirror => _mirror;
        internal EncounterValues Values => _values;
        internal uint Room => _roomReady ? _room : 0;
        internal KillCredits Credits => _credits;
        internal bool PartnerListening => _partnerListening;

        public EncounterSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
            _mainThread = Environment.CurrentManagedThreadId;
            _mirror = new EncounterMirror(send, log, () => _room);
            _values = new EncounterValues(TryFindOwner, id => _enemies.TryGetValue(id, out Enemy enemy) && enemy.Health != null ? enemy.Root : null,
                _mirror.TryFind, _mirror.Find);
            _mirror.Use(_values);
        }

        // ---------------- WHO IS WHAT ----------------

        internal static bool InDungeon => PlayerFarming.Location != FollowerLocation.None &&
            (LocationManager.LocationIsDungeon(PlayerFarming.Location) || GameManager.IsDungeon(PlayerFarming.Location));

        // Host with or without a partner, so that routines started before somebody joins are recognised too.
        private bool Hosting => _runtime.Session.IsActive && Host && InDungeon;
        // Client whose enemies are the host's.
        internal bool Following => _runtime.Session.IsClient && _runtime.Session.Phase == ConnectionPhase.InGame && InDungeon;

        private bool IsEnemy(Health health)
        {
            if (health == null || health.isPlayer || health.isPlayerAlly) return false;
            if (_byHealth.ContainsKey(health.GetInstanceID())) return true;
            if (health.team != Health.Team.Team2 && !(health.team == Health.Team.KillAll && health.GetComponent<UnitObject>() != null)) return false;
            return !IsWeapon(health);
        }

        internal bool IsWeapon(Health health)
        {
            int key = health.GetInstanceID();
            if (!_weapons.TryGetValue(key, out bool weapon)) _weapons[key] = weapon = EncounterMirror.IsPartOfWeapon(health);
            return weapon;
        }

        private static Health HealthOf(MonoBehaviour brain)
        {
            if (brain is UnitObject unit && unit.health != null) return unit.health;
            return brain.GetComponentInParent<Health>();
        }

        // Client: an enemy whose decisions the host makes.
        internal bool IsPuppet(Health health) => Following && IsEnemy(health) && !_dead.Contains(health.GetInstanceID());

        internal bool TryGetId(Health health, out int id)
        {
            bool known = _byHealth.TryGetValue(health.GetInstanceID(), out Enemy enemy);
            id = known ? enemy.Id : 0;
            return known;
        }

        internal bool TryGetHealth(int id, out Health health)
        {
            health = _enemies.TryGetValue(id, out Enemy enemy) ? enemy.Health : null;
            return health != null;
        }

        private bool TryFindOwner(Transform node, out int id, out Transform root)
        {
            for (Transform current = node; current != null; current = current.parent)
            {
                Health health = current.GetComponent<Health>();
                if (health == null) continue;
                if (!_byHealth.TryGetValue(health.GetInstanceID(), out Enemy enemy))
                {
                    // Summoned this very frame.
                    if (!Hosting || !_roomReady || !IsEnemy(health) || _dead.Contains(health.GetInstanceID())) continue;
                    enemy = Register(health, false);
                }
                id = enemy.Id;
                root = enemy.Root;
                return true;
            }
            id = 0;
            root = null;
            return false;
        }

        // ---------------- BRAINS ----------------

        // Called for every coroutine that starts. False: do not start it.
        internal bool BeforeCoroutine(MonoBehaviour owner, ref IEnumerator routine)
        {
            if (routine == null || !_runtime.Session.IsActive) return true;
            if (Host)
            {
                if (EncounterContext.BrainRunning || IsLivingBrain(owner, routine)) routine = EncounterContext.WrapBrain(routine);
                return true;
            }
            if (!Following) return true;
            MonoBehaviour brain = EncounterContext.BrainOf(owner, routine);
            if (brain == null) return true;
            if (EncounterContext.IsWave(brain)) return false;
            Health health = HealthOf(brain);
            if (health == null) return !EncounterContext.IsHelperBrain(brain.GetType());
            if (IsDying(health))
            {
                // A boss' death writes progress the host has written as well.
                if (health.CompareTag("Boss") || (brain as UnitObject)?.IsBoss == true)
                    routine = EncounterContext.WrapQuiet(routine, _runtime.CultState.Quiet);
                return true;
            }
            return !IsPuppet(health);
        }

        private bool IsDying(Health health) => _dead.Contains(health.GetInstanceID()) || _runtime.CombatSync.IsDyingNow(health);

        private bool IsLivingBrain(MonoBehaviour owner, IEnumerator routine)
        {
            if (!InDungeon) return false;
            MonoBehaviour brain = EncounterContext.BrainOf(owner, routine);
            if (brain == null || EncounterContext.IsWave(brain)) return false;
            Health health = HealthOf(brain);
            if (health == null) return EncounterContext.IsHelperBrain(brain.GetType());
            return IsEnemy(health) && !IsDying(health);
        }

        // Called around every Update of an enemy brain. False: the client leaves it to the host.
        internal bool BeforeBrainUpdate(MonoBehaviour brain, out bool thinking)
        {
            thinking = false;
            if (!_runtime.Session.IsActive || !InDungeon) return true;
            bool wave = EncounterContext.IsWave(brain);
            if (wave) return !Following;
            Health health = HealthOf(brain);
            if (health == null)
            {
                if (!EncounterContext.IsHelperBrain(brain.GetType())) return true;
                thinking = Host;
                return Host || !Following;
            }
            if (!IsEnemy(health) || _dead.Contains(health.GetInstanceID())) return true;
            thinking = Host;
            return Host || !Following;
        }

        // Spine events call attack code. The host runs it as part of the brain, the client keeps the events from it.
        internal static bool IsSilenced(Spine.AnimationState state) => !_brainsAreHere && _skeletons.Contains(state);
        internal static bool IsThinking(Spine.AnimationState state) =>
            _brainsAreHere && Environment.CurrentManagedThreadId == _mainThread && _skeletons.Contains(state);

        private void RefreshSkeletons()
        {
            var skeletons = new HashSet<Spine.AnimationState>();
            foreach (Enemy enemy in _enemies.Values)
                if (enemy.Health != null) skeletons.UnionWith(enemy.Body.AnimationStates());
            _brainsAreHere = Host;
            _skeletons = skeletons;
        }

        // ---------------- ROOMS ----------------

        internal static bool TryGetScope(out EncounterScope scope)
        {
            scope = default;
            if (!InDungeon) return false;
            Transform root = EncounterValues.RoomRoot;
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (biome != null)
            {
                if (biome.CurrentRoom == null || root == null || !root.gameObject.activeInHierarchy) return false;
                scope = new EncounterScope
                {
                    Location = (int)biome.DungeonLocation,
                    Seed = biome.Seed,
                    Floor = GameManager.CurrentDungeonFloor,
                    X = biome.CurrentX,
                    Y = biome.CurrentY
                };
                return true;
            }
            // Boss arenas without a generated map.
            int seed = 17;
            foreach (char c in SceneManager.GetActiveScene().name) seed = unchecked(seed * 31 + c);
            scope = new EncounterScope { Location = (int)PlayerFarming.Location, Seed = seed };
            return true;
        }

        private void EnterRoom(EncounterScope scope)
        {
            ForgetRoom();
            _scope = scope;
            _room = scope.Key;
            // Both players came here together, so nothing in this room has moved unseen.
            _fromStart = _continuous;
            _surveyed = false;
            if (!Host) _ledger.EnterRoom(_room);
        }

        private void ForgetRoom()
        {
            _enemies.Clear();
            _byHealth.Clear();
            _dead.Clear();
            _weapons.Clear();
            _credits.Clear();
            _bodies.Clear();
            _corpses.Clear();
            _corpseHealth.Clear();
            _ledger.Clear();
            _late.Clear();
            _rounds.Clear();
            _strays.Clear();
            _awaited.Clear();
            _mirror.Clear();
            _mirror.Open = false;
            _lastRound = null;
            _partnerListening = false;
            _nextRequest = 0f;
            _room = 0;
            _scope = default;
            _skeletons = new HashSet<Spine.AnimationState>();
        }

        // Every frame while both players are in game.
        public void Tick()
        {
            _continuous = Time.frameCount - _lastTick <= 1;
            _lastTick = Time.frameCount;
            _roomReady = TryGetScope(out EncounterScope scope);
            if (!_roomReady)
            {
                // The respawn room hides the dungeon for a while; leaving the dungeon ends it.
                if (!InDungeon && _room != 0) ForgetRoom();
                _mirror.Open = false;
                return;
            }
            if (!scope.Equals(_scope) || _room == 0) EnterRoom(scope);
            if (Host) HostTick();
            else ClientTick();
        }

        // Host only: the partner just joined or asked for a full refresh.
        public void Resync()
        {
            if (Host && _partnerListening) SendRoster();
        }

        // A single-mode scene load replaced every scene object.
        public void LeaveScene()
        {
            ForgetRoom();
            EncounterPrefabs.Release();
            _roomReady = false;
        }

        // Disconnected.
        public void Reset()
        {
            ForgetRoom();
            _roomReady = false;
            _partnerScope = null;
        }

        internal NetWriter Begin(EncounterMessage message, int size = 64)
        {
            NetWriter w = new NetWriter(PacketType.EncounterSync, size);
            w.WriteByte((byte)message);
            if (message != EncounterMessage.Roster && message != EncounterMessage.RoomReady) w.WriteUInt32(_room);
            return w;
        }

        internal void Send(NetWriter w) => _send(w.ToArray(), DeliveryMode.ReliableOrdered);

        // ---------------- HOST: REGISTRY ----------------

        private void HostTick()
        {
            CollectUnknown();
            _scratch.Clear();
            _scratch.AddRange(_enemies.Values);
            foreach (Enemy enemy in _scratch) Observe(enemy);

            if (!_partnerListening && _partnerScope.HasValue && _partnerScope.Value.Equals(_scope))
            {
                _partnerListening = true;
                SendRoster();
            }
            _mirror.Open = _partnerListening;
            _mirror.HostTick();
            if (_partnerListening) AnnounceLostBodies();
        }

        private void AnnounceLostBodies()
        {
            if (_bodies.Count == 0) return;
            _lostBodies.Clear();
            foreach (var body in _bodies)
                // One that was raised from the dead is registered under a new id by now.
                if (body.Value == null || IsPooled(body.Value) || !body.Value.gameObject.activeInHierarchy || body.Value.HP > 0f) _lostBodies.Add(body.Key);
            foreach (int id in _lostBodies)
            {
                _bodies.Remove(id);
                SendDespawn(id);
            }
        }

        private void CollectUnknown()
        {
            _healths.Clear();
            List<Health> all = Health.allUnits;
            for (int i = 0; i < all.Count; i++)
            {
                Health health = all[i];
                if (health == null || _byHealth.ContainsKey(health.GetInstanceID()) || !IsEnemy(health)) continue;
                if (_dead.Contains(health.GetInstanceID()))
                {
                    // Raised from the dead, or handed out again by the object pool.
                    if (health.HP <= 0f) continue;
                    _dead.Remove(health.GetInstanceID());
                }
                _healths.Add(health);
            }
            foreach (Health health in _healths) Register(health, false);
            _surveyed = true;
        }

        private Enemy Register(Health health, bool fromSpawner)
        {
            Enemy enemy = new Enemy
            {
                Id = ++_nextId,
                Health = health,
                Unit = health.GetComponent<UnitObject>(),
                Root = health.transform,
                Name = EncounterPrefabs.NameOf(health.gameObject),
                Path = EncounterValues.PathOf(health.transform),
                Body = new EncounterBody(health.transform),
                FromSpawner = fromSpawner,
                SinceSpawn = _fromStart || _surveyed
            };
            enemy.Vitals = ReadVitals(health, enemy.Unit);
            _enemies.Add(enemy.Id, enemy);
            _byHealth[health.GetInstanceID()] = enemy;
            RefreshSkeletons();
            if (_partnerListening)
            {
                NetWriter w = Begin(EncounterMessage.Spawn, 512);
                WriteEnemy(w, enemy);
                Send(w);
            }
            return enemy;
        }

        // The native spawn portal took an enemy: it exists from now on but appears when the portal opens.
        internal void OnSpawnerStarted(GameObject spawned)
        {
            Health health = spawned != null ? spawned.GetComponent<Health>() : null;
            if (health == null || !InDungeon || !_runtime.Session.IsActive) return;
            if (!Host)
            {
                if (!EncounterContext.Applying && Following) _awaited.Add(spawned);
                return;
            }
            if (!Connected || !_roomReady || !IsEnemy(health)) return;
            _dead.Remove(health.GetInstanceID());
            if (_byHealth.TryGetValue(health.GetInstanceID(), out Enemy known)) Forget(known);
            Register(health, true);
        }

        private void Forget(Enemy enemy)
        {
            _enemies.Remove(enemy.Id);
            if (!ReferenceEquals(enemy.Health, null)) _byHealth.Remove(enemy.Health.GetInstanceID());
            RefreshSkeletons();
            if (_partnerListening) SendDespawn(enemy.Id);
        }

        private void SendDespawn(int id)
        {
            NetWriter w = Begin(EncounterMessage.Despawn, 16);
            w.WriteInt32(id);
            Send(w);
        }

        private static bool IsPooled(Component component) =>
            component.transform.parent != null && component.transform.parent == ObjectPool.instance.transform;

        private static EnemyVitals ReadVitals(Health health, UnitObject unit)
        {
            EnemyVitals vitals = new EnemyVitals { Hp = health.HP, TotalHp = health.totalHP };
            if (health.gameObject.activeSelf) vitals.Flags |= EnemyFlags.Active;
            if (health.enabled) vitals.Flags |= EnemyFlags.HealthEnabled;
            if (health.invincible) vitals.Flags |= EnemyFlags.Invincible;
            if (health.untouchable) vitals.Flags |= EnemyFlags.Untouchable;
            if (unit == null || unit.enabled) vitals.Flags |= EnemyFlags.BrainEnabled;
            if (health.HasShield) vitals.Flags |= EnemyFlags.Shielded;
            if (health.IsDeflecting) vitals.Flags |= EnemyFlags.Deflecting;
            if (health.IsPoisoned) vitals.Ailments |= EnemyAilments.Poison;
            if (health.IsBurned) vitals.Ailments |= EnemyAilments.Burn;
            if (health.IsIced) vitals.Ailments |= EnemyAilments.Ice;
            if (health.IsCharmed) vitals.Ailments |= EnemyAilments.Charm;
            if (health.IsElectrified) vitals.Ailments |= EnemyAilments.Electrified;
            if (health.TimeFrozen) vitals.Ailments |= EnemyAilments.Frozen;
            return vitals;
        }

        private static readonly AccessTools.FieldRef<EnemyScuttleSwiper, GameObject> AmbushTarget =
            AccessTools.FieldRefAccess<EnemyScuttleSwiper, GameObject>("TargetObject");

        // One that waits in ambush picks a player when the fight begins and then waits for that one only. On one screen both are
        // never far apart, but here one of them could walk around below it for ever.
        private static void WatchBothPlayers(EnemyScuttleSwiper ambusher)
        {
            if (!ambusher.health.invincible || ambusher.StartHidden == EnemyScuttleSwiper.StartingStates.Wandering || AmbushTarget(ambusher) == null) return;
            Vector3 place = (ambusher.HiddenOffsetIsGlobalPosition ? Vector3.zero : ambusher.transform.position) + ambusher.HiddenOffset;
            float nearest = float.PositiveInfinity;
            foreach (PlayerFarming player in PlayerFarming.players)
            {
                if (player == null || !player.gameObject.activeInHierarchy || player.IsKnockedOut) continue;
                float distance = Vector3.Distance(place, player.transform.position);
                if (distance >= nearest) continue;
                nearest = distance;
                AmbushTarget(ambusher) = player.gameObject;
            }
        }

        private void Observe(Enemy enemy)
        {
            if (enemy.Health == null || IsPooled(enemy.Health))
            {
                Forget(enemy);
                return;
            }
            if (enemy.Unit is EnemyScuttleSwiper ambusher) WatchBothPlayers(ambusher);
            EnemyVitals vitals = ReadVitals(enemy.Health, enemy.Unit);
            bool changed = !vitals.Equals(enemy.Vitals);
            enemy.Vitals = vitals;
            bool parts = enemy.Body.PartsChanged();
            if (!_partnerListening) return;
            if (changed)
            {
                NetWriter w = Begin(EncounterMessage.Vitals, 24);
                w.WriteInt32(enemy.Id);
                vitals.Write(w);
                Send(w);
            }
            if (enemy.Body.AnimationChanged())
            {
                NetWriter w = Begin(EncounterMessage.Animation, 96);
                w.WriteInt32(enemy.Id);
                enemy.Body.WriteChangedAnimation(w);
                Send(w);
            }
            // After the animation: a new state may flip hitboxes on the copy.
            if (parts)
            {
                NetWriter w = Begin(EncounterMessage.Parts, 96);
                w.WriteInt32(enemy.Id);
                enemy.Body.WriteChangedParts(w);
                Send(w);
            }
        }

        private static byte ModifierCode(UnitObject unit) =>
            unit != null && unit.HasModifier ? (byte)ModifierOf(unit).Modifier : EnemyDescriptor.NoModifier;

        private void WriteEnemy(NetWriter w, Enemy enemy)
        {
            Vector3 position = enemy.Root.position;
            new EnemyDescriptor
            {
                Id = enemy.Id,
                Name = enemy.Name,
                Path = enemy.Path,
                X = position.x,
                Y = position.y,
                Z = position.z,
                Scale = enemy.Root.localScale.x,
                Modifier = ModifierCode(enemy.Unit),
                // A portal that has already opened is not played again for a late arrival.
                FromSpawner = enemy.FromSpawner && !enemy.Vitals.Has(EnemyFlags.Active),
                Vitals = enemy.Vitals
            }.Write(w);
            NetWriter content = new NetWriter(512);
            enemy.Body.WriteAllAnimation(content);
            w.WriteBytes(content.ToArray());
            content = new NetWriter(1024);
            enemy.Body.WriteAllParts(content, enemy.SinceSpawn);
            w.WriteBytes(content.ToArray());
        }

        private void SendRoster()
        {
            NetWriter w = new NetWriter(PacketType.EncounterSync, 4096);
            w.WriteByte((byte)EncounterMessage.Roster);
            _scope.Write(w);
            _scratch.Clear();
            foreach (Enemy enemy in _enemies.Values)
                if (enemy.Health != null) _scratch.Add(enemy);
            w.WriteUInt16((ushort)_scratch.Count);
            foreach (Enemy enemy in _scratch) WriteEnemy(w, enemy);
            Send(w);
            if (_bossManager != null && _bossManager.gameObject.activeInHierarchy) SendBoss();
            if (_lastRound.HasValue) SendRound(_lastRound.Value);
            _mirror.Open = true;
            _mirror.ResendAll();
            _runtime.Broken.Tell(_scope);
            _log.Info($"[ENCOUNTER] Sent {_scratch.Count} enemies of {_scope}.");
        }

        // 20 Hz, from the runtime.
        internal void SendMotion()
        {
            if (!_partnerListening || !_roomReady) return;
            _motion.Clear();
            foreach (Enemy enemy in _enemies.Values)
            {
                if (enemy.Health == null || !enemy.Health.gameObject.activeInHierarchy) continue;
                Vector3 position = enemy.Root.position;
                StateMachine state = enemy.Unit != null ? enemy.Unit.state : null;
                _motion.Add(new EnemyMotion
                {
                    Id = enemy.Id,
                    X = position.x,
                    Y = position.y,
                    Z = position.z,
                    Facing = state != null ? state.facingAngle : 0f,
                    Look = state != null ? state.LookAngle : 0f
                });
            }
            _motionSequence++;
            for (int start = 0; start < _motion.Count; start += EnemyMotion.MaxPerPacket)
                _send(EnemyMotion.Serialize(_room, _motionSequence, _motion, start, Math.Min(EnemyMotion.MaxPerPacket, _motion.Count - start)),
                    DeliveryMode.UnreliableSequenced);
        }

        // Host: Health.DealDamage went through. The client repeats it, so this also ends the enemy's registration on death.
        internal void SendHit(Health victim, EnemyHitEvent hit)
        {
            if (!_byHealth.TryGetValue(victim.GetInstanceID(), out Enemy enemy))
            {
                if (hit.Died) _dead.Add(victim.GetInstanceID());
                return;
            }
            if (hit.Died)
            {
                _credits.Confirm(enemy.Id, hit.Source);
                _dead.Add(victim.GetInstanceID());
                _enemies.Remove(enemy.Id);
                _byHealth.Remove(victim.GetInstanceID());
                RefreshSkeletons();
            }
            else
            {
                enemy.Vitals.Hp = victim.HP;
                enemy.Vitals.TotalHp = victim.totalHP;
            }
            if (!_partnerListening) return;
            if (hit.Died) _bodies[enemy.Id] = victim;
            hit.Room = _room;
            hit.Id = enemy.Id;
            hit.Sequence = ++_nextHit;
            _send(hit.Serialize(), DeliveryMode.ReliableOrdered);
        }

        // ---------------- WAVES AND BOSS CHOICE ----------------

        internal void OnRoundStarted(EnemyRoundsBase rounds, int round, int total)
        {
            if (!Hosting) return;
            _lastRound = (EncounterValues.PathOf(rounds.transform), round, total, false);
            if (_partnerListening) SendRound(_lastRound.Value);
        }

        internal void OnRoundsCompleted(EnemyRoundsBase rounds)
        {
            if (!Hosting) return;
            _lastRound = (EncounterValues.PathOf(rounds.transform), rounds.CurrentRound, rounds.TotalRounds, true);
            if (_partnerListening) SendRound(_lastRound.Value);
        }

        private void SendRound((string Path, int Round, int Total, bool Completed) round)
        {
            NetWriter w = Begin(round.Completed ? EncounterMessage.RoundsCompleted : EncounterMessage.RoundStarted, 96);
            w.WriteString(round.Path);
            w.WriteInt32(round.Round);
            w.WriteInt32(round.Total);
            Send(w);
        }

        private void ApplyRound(NetReader r, bool completed)
        {
            string path = r.ReadString();
            int round = r.ReadInt32();
            int total = r.ReadInt32();
            EnemyRoundsBase rounds = EncounterValues.FindPath(path)?.GetComponent<EnemyRoundsBase>();
            if (rounds == null) rounds = EnemyRoundsBase.Instance;
            if (rounds == null) return;
            if (!_rounds.TryGetValue(path, out RoundProgress progress)) _rounds.Add(path, progress = new RoundProgress());
            if (completed)
            {
                if (!progress.Complete()) return;
                Action callback = RoundsCallback(rounds);
                SetRoundsCompleted.Invoke(rounds, new object[] { true });
                (rounds as EnemyRounds)?.Callback?.Invoke();
                callback?.Invoke();
                UIEnemyRoundsHUD.Hide();
                AudioManager.Instance.SetMusicCombatState(active: false);
                if (rounds is EnemyRounds) Interaction_Chest.Instance?.Reveal();
                if (EnemyRoundsBase.Instance == rounds) EnemyRoundsBase.Instance = null;
                return;
            }
            if (!progress.Start(round)) return;
            if (!rounds.gameObject.activeSelf) rounds.gameObject.SetActive(true);
            EnemyRoundsBase.Instance = rounds;
            // CurrentRound counts from one; the native index does not include the enemies that were already in the room.
            if (rounds is EnemyRounds waves) WaveIndex(waves) = round - (waves.EnemyList.Count > 0 ? 1 : 0);
            else if (rounds is EnemyRoundsRandom random) RandomWaveIndex(random) = round - (StartingEnemies(random).Count > 0 ? 1 : 0);
            rounds.RoundStarted(round, total);
        }

        // Late-game miniboss rooms draw their boss from UnityEngine.Random.
        internal void OnBossChosen(MonoBehaviour manager)
        {
            if (!Hosting) return;
            _bossManager = manager;
            if (_partnerListening) SendBoss();
        }

        private void SendBoss()
        {
            Traverse native = Traverse.Create(_bossManager);
            MiniBossController boss = native.Field("CurrentMiniBoss").GetValue<MiniBossController>();
            if (boss == null) return;
            NetWriter w = Begin(EncounterMessage.BossChosen, 128);
            w.WriteString(EncounterValues.PathOf(_bossManager.transform));
            w.WriteString(boss.name);
            w.WriteInt32(_bossManager is MiniBossManager ? (int)native.Field("ForceReward").GetValue<InventoryItem.ITEM_TYPE>() : 0);
            Send(w);
        }

        private void ApplyBoss(NetReader r)
        {
            string path = r.ReadString();
            string name = r.ReadString();
            int reward = r.ReadInt32();
            Transform place = EncounterValues.FindPath(path);
            MonoBehaviour manager = place != null ? (MonoBehaviour)place.GetComponent<MiniBossManager>() ?? place.GetComponent<OtherMinibossManager>() : null;
            if (manager == null) manager = UnityEngine.Object.FindObjectOfType<MiniBossManager>();
            if (manager == null) return;
            Traverse native = Traverse.Create(manager);
            if (manager is MiniBossManager) native.Field("ForceReward").SetValue((InventoryItem.ITEM_TYPE)reward);
            MiniBossController current = native.Field("CurrentMiniBoss").GetValue<MiniBossController>();
            if (current != null && current.name == name) return;
            MiniBossController[] encounters = manager.GetComponentsInChildren<MiniBossController>(includeInactive: true);
            MiniBossController chosen = Array.Find(encounters, encounter => encounter.name == name);
            if (chosen == null) return;
            native.Field("CurrentMiniBoss").SetValue(chosen);
            foreach (MiniBossController encounter in encounters) encounter.gameObject.SetActive(encounter == chosen);
            chosen.transform.position = Vector3.zero;
            _log.Info($"[ENCOUNTER] The host's boss is {name}.");
        }

        // ---------------- PACKETS ----------------

        // Every packet of type PacketType.EncounterSync, from either side.
        public void Handle(NetReader r)
        {
            EncounterMessage kind = (EncounterMessage)r.ReadByte();
            if (!EncounterPackets.IsForRole(kind, Host)) return;
            if (kind == EncounterMessage.RoomReady)
            {
                _partnerScope = EncounterScope.Read(r);
                // Repeated when the roster got lost with a room change.
                _partnerListening = false;
                return;
            }
            if (kind == EncounterMessage.Roster)
            {
                ReceiveRoster(r);
                return;
            }
            uint room = r.ReadUInt32();
            if (_runtime.CombatSync.HandleEncounter(kind, room, r)) return;
            if (!_ledger.Accepts(room)) return;
            switch (kind)
            {
                case EncounterMessage.Spawn:
                    Bind(new List<EnemyArrival> { EnemyArrival.Read(r) }, complete: false);
                    break;
                case EncounterMessage.Despawn:
                {
                    int id = r.ReadInt32();
                    _enemies.TryGetValue(id, out Enemy enemy);
                    if (_ledger.Remove(id) && enemy?.Health != null) TakeAway(enemy.Health);
                    if (enemy != null) Detach(enemy);
                    // Died here before: its own death has a little longer to finish.
                    _corpses.HostLost(id, Time.time);
                    break;
                }
                case EncounterMessage.Vitals:
                {
                    int id = r.ReadInt32();
                    EnemyVitals vitals = EnemyVitals.Read(r);
                    if (Living(id, out Enemy enemy)) ApplyVitals(enemy, vitals);
                    break;
                }
                case EncounterMessage.Animation:
                    Living(r.ReadInt32(), out Enemy animated);
                    using (EncounterContext.Apply()) EncounterBody.ReadAnimation(r, animated?.Body, joining: false);
                    break;
                case EncounterMessage.Parts:
                    Living(r.ReadInt32(), out Enemy moved);
                    using (EncounterContext.Apply()) EncounterBody.ReadParts(r, moved?.Body);
                    break;
                case EncounterMessage.RoundStarted:
                    using (EncounterContext.Apply()) ApplyRound(r, completed: false);
                    break;
                case EncounterMessage.RoundsCompleted:
                    using (EncounterContext.Apply()) ApplyRound(r, completed: true);
                    break;
                case EncounterMessage.BossChosen:
                    using (EncounterContext.Apply()) ApplyBoss(r);
                    break;
            }
        }

        // PacketType.ProjectileSpawn.
        internal void HandleMirror(NetReader r)
        {
            if (_ledger.Accepts(r.ReadUInt32())) _mirror.Handle(r);
        }

        internal void ApplyMotion(NetReader r)
        {
            uint room = r.ReadUInt32();
            uint sequence = r.ReadUInt32();
            int count = EncounterPackets.ReadCount(r, EnemyMotion.Bytes);
            if (!_ledger.AcceptsMotion(room, sequence)) return;
            for (int i = 0; i < count; i++)
            {
                EnemyMotion motion = EnemyMotion.Read(r);
                if (!Living(motion.Id, out Enemy enemy)) continue;
                enemy.Target = new Vector3(motion.X, motion.Y, motion.Z);
                if (enemy.Unit == null || enemy.Unit.state == null) continue;
                enemy.Unit.state.facingAngle = motion.Facing;
                enemy.Unit.state.LookAngle = motion.Look;
            }
        }

        private bool Living(int id, out Enemy enemy) =>
            _enemies.TryGetValue(id, out enemy) && enemy.Health != null && _ledger.IsAlive(id);

        // ---------------- CLIENT: COPIES ----------------

        private struct EnemyArrival
        {
            public EnemyDescriptor Descriptor;
            public byte[] Animation;
            public byte[] Parts;

            public static EnemyArrival Read(NetReader r) => new EnemyArrival
            {
                Descriptor = EnemyDescriptor.Read(r),
                Animation = r.ReadBytes(),
                Parts = r.ReadBytes()
            };
        }

        private void ReceiveRoster(NetReader r)
        {
            EncounterScope scope = EncounterScope.Read(r);
            int count = EncounterPackets.ReadCount(r, EnemyDescriptor.MinimumBytes + 8);
            var arrivals = new List<EnemyArrival>(count);
            for (int i = 0; i < count; i++) arrivals.Add(EnemyArrival.Read(r));
            if (!_roomReady || !scope.Equals(_scope) || !_ledger.BeginRoster(scope.Key)) return;

            _mirror.Clear();
            _late.Clear();
            var present = new HashSet<int>();
            foreach (EnemyArrival arrival in arrivals) present.Add(arrival.Descriptor.Id);
            foreach (int id in _ledger.Known())
            {
                if (present.Contains(id)) continue;
                _enemies.TryGetValue(id, out Enemy gone);
                if (_ledger.Remove(id) && gone?.Health != null) TakeAway(gone.Health);
                if (gone != null) Detach(gone);
            }
            Bind(arrivals, complete: true);
            _log.Info($"[ENCOUNTER] {_enemies.Count} of {count} host enemies stand in {scope}.");
        }

        private void Bind(List<EnemyArrival> arrivals, bool complete)
        {
            var missing = new List<EnemyArrival>();
            foreach (EnemyArrival arrival in arrivals)
            {
                int id = arrival.Descriptor.Id;
                if (_enemies.TryGetValue(id, out Enemy known) && known.Health == null)
                {
                    // Our copy was destroyed without the host's saying so.
                    Detach(known);
                    _ledger.Forget(id);
                }
                if (_ledger.Admit(id)) missing.Add(arrival);
                else if (Living(id, out known)) Refresh(known, arrival);
            }
            if (missing.Count == 0 && !complete) return;

            var descriptors = missing.ConvertAll(arrival => arrival.Descriptor);
            List<Health> candidates = Unbound(descriptors);
            var local = candidates.ConvertAll(health => new LocalEnemy
            {
                Name = EncounterPrefabs.NameOf(health.gameObject),
                Path = EncounterValues.PathOf(health.transform),
                X = health.transform.position.x,
                Y = health.transform.position.y
            });
            EnemyBinding binding = EnemyBinder.Bind(descriptors, local, BindDistance);
            foreach (var match in binding.Matches) Attach(candidates[match.Value], missing[match.Key]);
            foreach (int index in binding.Missing)
            {
                Health created = Create(missing[index].Descriptor);
                if (created != null)
                {
                    Attach(created, missing[index]);
                    continue;
                }
                // Somebody who joins in the middle of a fight hears of the enemies before this room has loaded its own.
                _ledger.Forget(missing[index].Descriptor.Id);
                _late.Add(missing[index]);
            }
            if (complete)
                foreach (int index in binding.Extra)
                    // Inactive ones wait for the host's nest, wave or cutscene to release them.
                    if (candidates[index].gameObject.activeInHierarchy && !IsInsideBound(candidates[index])) TakeAway(candidates[index]);
            RefreshSkeletons();
        }

        private List<Health> Unbound(List<EnemyDescriptor> wanted)
        {
            var found = new List<Health>();
            void Consider(Health health)
            {
                if (health != null && !_byHealth.ContainsKey(health.GetInstanceID()) && IsEnemy(health) && !found.Contains(health)) found.Add(health);
            }
            foreach (Health health in Health.allUnits) Consider(health);
            foreach (GameObject awaited in _awaited)
                if (awaited != null) Consider(awaited.GetComponent<Health>());
            // Enemies the room holds back, for example in a nest or behind a boss phase.
            foreach (EnemyDescriptor descriptor in wanted)
            {
                Transform place = EncounterValues.FindPath(descriptor.Path);
                if (place != null) Consider(place.GetComponent<Health>());
            }
            return found;
        }

        private bool IsInsideBound(Health health)
        {
            for (Transform node = health.transform.parent; node != null; node = node.parent)
            {
                Health owner = node.GetComponent<Health>();
                if (owner != null && _byHealth.ContainsKey(owner.GetInstanceID())) return true;
            }
            return false;
        }

        private Health Create(EnemyDescriptor descriptor)
        {
            GameObject prefab = EncounterPrefabs.Find(descriptor.Name);
            if (prefab == null) return null;
            int parentEnd = descriptor.Path.LastIndexOf('\n');
            Transform parent = parentEnd > 0 ? EncounterValues.FindPath(descriptor.Path.Substring(0, parentEnd)) : null;
            if (parent == null) parent = EncounterValues.RoomRoot;
            Vector3 position = new Vector3(descriptor.X, descriptor.Y, descriptor.Z);
            using (EncounterContext.Apply())
            {
                GameObject go = ObjectPool.Spawn(prefab, parent, Vector3.zero, Quaternion.identity);
                go.transform.position = position;
                Health health = go.GetComponent<Health>();
                if (health == null)
                {
                    ObjectPool.Recycle(go);
                    return null;
                }
                UnitObject unit = go.GetComponent<UnitObject>();
                if (unit != null) unit.CanHaveModifier = false;
                if (descriptor.FromSpawner)
                {
                    go.SetActive(false);
                    EnemySpawner.CreateWithAndInitInstantiatedEnemy(position, parent, go);
                }
                return health;
            }
        }

        private void Attach(Health health, EnemyArrival arrival)
        {
            EnemyDescriptor descriptor = arrival.Descriptor;
            _dead.Remove(health.GetInstanceID());
            ForgetCorpse(health);
            _strays.Remove(health.GetInstanceID());
            _awaited.Remove(health.gameObject);
            Enemy enemy = new Enemy
            {
                Id = descriptor.Id,
                Health = health,
                Unit = health.GetComponent<UnitObject>(),
                Root = health.transform,
                Name = descriptor.Name,
                Path = descriptor.Path
            };
            using (EncounterContext.Apply())
            {
                if (enemy.Unit != null)
                {
                    // Routines that started before this machine knew it was a guest's.
                    enemy.Unit.StopAllCoroutines();
                    enemy.Unit.ClearPathsQuietly();
                    ApplyModifier(enemy.Unit, descriptor.Modifier);
                }
                enemy.Body = new EncounterBody(health.transform);
                _enemies[enemy.Id] = enemy;
                _byHealth[health.GetInstanceID()] = enemy;
                Refresh(enemy, arrival);
            }
            // The room's native chest opens when everything it tracks is dead.
            if (Interaction_Chest.Instance != null && enemy.Unit != null && !health.InanimateObject && health.team == Health.Team.Team2)
                Interaction_Chest.Instance.AddEnemy(health);
        }

        private static void ApplyModifier(UnitObject unit, byte code)
        {
            byte current = ModifierCode(unit);
            if (current == code) return;
            if (current != EnemyDescriptor.NoModifier) unit.RemoveModifier();
            if (code != EnemyDescriptor.NoModifier) unit.ForceSetModifier((EnemyModifier.ModifierType)code);
        }

        private void Refresh(Enemy enemy, EnemyArrival arrival)
        {
            EnemyDescriptor descriptor = arrival.Descriptor;
            enemy.Target = new Vector3(descriptor.X, descriptor.Y, descriptor.Z);
            enemy.Root.position = enemy.Target;
            ApplyVitals(enemy, descriptor.Vitals);
            using (EncounterContext.Apply())
            {
                float size = Mathf.Abs(enemy.Root.localScale.x);
                if (size > 0f && Mathf.Abs(descriptor.Scale) > 0f && !Mathf.Approximately(size, Mathf.Abs(descriptor.Scale)))
                    enemy.Root.localScale *= Mathf.Abs(descriptor.Scale) / size;
                EncounterBody.ReadAnimation(new NetReader(arrival.Animation), enemy.Body, joining: true);
                EncounterBody.ReadParts(new NetReader(arrival.Parts), enemy.Body);
            }
        }

        private void Detach(Enemy enemy)
        {
            _enemies.Remove(enemy.Id);
            if (!ReferenceEquals(enemy.Health, null)) _byHealth.Remove(enemy.Health.GetInstanceID());
            RefreshSkeletons();
        }

        // Removes a copy the way the host lost it: without a death.
        private void TakeAway(Health health)
        {
            Interaction_Chest.Instance?.Enemies.Remove(health);
            _byHealth.Remove(health.GetInstanceID());
            using (EncounterContext.Apply())
            {
                // Parts of a larger enemy go with it.
                if (IsInsideBound(health)) health.gameObject.SetActive(false);
                else ObjectPool.Recycle(health.gameObject);
            }
        }

        private void ApplyVitals(Enemy enemy, EnemyVitals vitals)
        {
            enemy.Vitals = vitals;
            Health health = enemy.Health;
            using (EncounterContext.Apply())
            {
                bool active = vitals.Has(EnemyFlags.Active);
                if (health.gameObject.activeSelf != active) health.gameObject.SetActive(active);
                health.totalHP = vitals.TotalHp;
                bool healed = vitals.Hp > health.HP;
                health.HP = vitals.Hp;
                RestoreFlags(enemy);
                ApplyAilments(health, vitals.Ailments);
                if (healed && UIBossHUD.Instance != null) UIBossHUD.Instance.OnBossHit(null, Vector3.zero, Health.AttackTypes.Melee);
            }
        }

        // What the host last said, after native code ran on the copy.
        private static void RestoreFlags(Enemy enemy)
        {
            Health health = enemy.Health;
            EnemyVitals vitals = enemy.Vitals;
            if (health.enabled != vitals.Has(EnemyFlags.HealthEnabled)) health.enabled = vitals.Has(EnemyFlags.HealthEnabled);
            if (enemy.Unit != null && enemy.Unit.enabled != vitals.Has(EnemyFlags.BrainEnabled)) enemy.Unit.enabled = vitals.Has(EnemyFlags.BrainEnabled);
            health.invincible = vitals.Has(EnemyFlags.Invincible);
            health.untouchable = vitals.Has(EnemyFlags.Untouchable);
            health.HasShield = vitals.Has(EnemyFlags.Shielded);
            health.IsDeflecting = vitals.Has(EnemyFlags.Deflecting);
        }

        private static void ApplyAilments(Health health, EnemyAilments ailments)
        {
            bool Wanted(EnemyAilments ailment) => (ailments & ailment) != 0;
            // Native ailments exclude each other, so the old one has to go first.
            if (health.IsPoisoned && !Wanted(EnemyAilments.Poison)) health.ClearPoison();
            if (health.IsBurned && !Wanted(EnemyAilments.Burn)) health.ClearBurn();
            if (health.IsIced && !Wanted(EnemyAilments.Ice)) health.ClearIce();
            if (health.IsCharmed && !Wanted(EnemyAilments.Charm)) health.ClearCharm();
            if (health.IsElectrified && !Wanted(EnemyAilments.Electrified)) health.ClearElectrified();
            if (health.TimeFrozen && !Wanted(EnemyAilments.Frozen)) health.ClearFreezeTime();
            if (!health.IsPoisoned && Wanted(EnemyAilments.Poison)) health.AddPoison(null);
            if (!health.IsBurned && Wanted(EnemyAilments.Burn)) health.AddBurn(null);
            if (!health.IsIced && Wanted(EnemyAilments.Ice)) health.AddIce();
            if (!health.IsCharmed && Wanted(EnemyAilments.Charm)) health.AddCharm();
            if (!health.IsElectrified && Wanted(EnemyAilments.Electrified)) health.AddElectrified(null);
            if (!health.TimeFrozen && Wanted(EnemyAilments.Frozen)) health.AddFreezeTime();
        }

        // Client: decides whether a hit from the host is new, and hands out the copy it belongs to.
        internal HitDecision AcceptHit(EnemyHitEvent hit, out Health health)
        {
            health = null;
            if (!_ledger.Accepts(hit.Room)) return HitDecision.Ignore;
            HitDecision decision = _ledger.Hit(hit.Id, hit.Sequence, hit.Died);
            if (decision == HitDecision.Ignore || !_enemies.TryGetValue(hit.Id, out Enemy enemy) || enemy.Health == null) return HitDecision.Ignore;
            health = enemy.Health;
            if (decision == HitDecision.Kill)
            {
                _dead.Add(health.GetInstanceID());
                Detach(enemy);
                // A boss' death is a scene of its own that must not be cut off.
                if (!health.CompareTag("Boss") && enemy.Unit?.IsBoss != true)
                {
                    ForgetCorpse(health);
                    _corpses.Died(enemy.Id);
                    _corpseHealth[enemy.Id] = health;
                }
            }
            return decision;
        }

        // This object is a living enemy again, or died anew under another id.
        private void ForgetCorpse(Health health)
        {
            foreach (var corpse in _corpseHealth)
            {
                if (!ReferenceEquals(corpse.Value, health)) continue;
                _corpses.Forget(corpse.Key);
                _corpseHealth.Remove(corpse.Key);
                return;
            }
        }

        private void ClearStuckCorpses()
        {
            foreach (int id in _corpses.TakeOverdue(Time.time))
            {
                if (!_corpseHealth.TryGetValue(id, out Health health)) continue;
                _corpseHealth.Remove(id);
                // Usually the native death has cleared it away already.
                if (health == null || IsPooled(health) || !health.gameObject.activeInHierarchy) continue;
                _log.Warn($"[ENCOUNTER] {health.name} (id {id}) is gone on the host but its death got stuck here; removing the body.");
                TakeAway(health);
            }
        }

        internal void AfterRepeatedHit(Health health, float hp)
        {
            if (health == null || !_byHealth.TryGetValue(health.GetInstanceID(), out Enemy enemy)) return;
            enemy.Vitals.Hp = hp;
            health.HP = hp;
            using (EncounterContext.Apply())
            {
                RestoreFlags(enemy);
                enemy.Body.Reapply();
            }
        }

        private const float LatePatience = 15f;
        private readonly List<EnemyArrival> _late = new List<EnemyArrival>();
        private float _lateSince, _nextLate;

        private void BindLate()
        {
            if (_late.Count == 0)
            {
                _lateSince = Time.unscaledTime;
                return;
            }
            if (Time.unscaledTime < _nextLate) return;
            _nextLate = Time.unscaledTime + 0.25f;
            var again = new List<EnemyArrival>(_late);
            _late.Clear();
            if (Time.unscaledTime - _lateSince > LatePatience)
            {
                foreach (EnemyArrival arrival in again) _log.Warn($"[ENCOUNTER] Could not create '{arrival.Descriptor.Name}'.");
                return;
            }
            Bind(again, complete: false);
            if (_late.Count < again.Count) _log.Info($"[ENCOUNTER] {again.Count - _late.Count} enemies came late, {_late.Count} still to come.");
        }

        private void ClientTick()
        {
            if (!_ledger.HasRoster && Time.unscaledTime >= _nextRequest && !MMTransition.IsPlaying)
            {
                _nextRequest = Time.unscaledTime + RequestInterval;
                NetWriter w = Begin(EncounterMessage.RoomReady, 24);
                _scope.Write(w);
                Send(w);
            }
            _mirror.ClientTick();
            BindLate();
            if (!_ledger.HasRoster || Time.unscaledTime < _nextSweep) return;
            _nextSweep = Time.unscaledTime + 0.5f;
            ClearStuckCorpses();
            _awaited.RemoveAll(go => go == null || go.activeInHierarchy);
            _healths.Clear();
            foreach (Health health in Health.allUnits)
                if (health != null && !_byHealth.ContainsKey(health.GetInstanceID()) && !_dead.Contains(health.GetInstanceID()) &&
                    IsEnemy(health) && !IsInsideBound(health)) _healths.Add(health);
            foreach (Health health in _healths)
            {
                int key = health.GetInstanceID();
                if (!_strays.TryGetValue(key, out float since)) _strays[key] = Time.unscaledTime;
                else if (Time.unscaledTime - since > StrayLifetime)
                {
                    _strays.Remove(key);
                    TakeAway(health);
                }
            }
        }

        // Every frame, from the runtime.
        internal void Interpolate(float deltaTime)
        {
            if (!Following || _enemies.Count == 0) return;
            float t = 1f - Mathf.Exp(-16f * Mathf.Clamp(deltaTime, 0.001f, 0.1f));
            foreach (Enemy enemy in _enemies.Values)
            {
                if (enemy.Health == null || !enemy.Health.gameObject.activeInHierarchy) continue;
                Vector3 position = enemy.Root.position;
                // Teleports and boss relocations do not slide.
                enemy.Root.position = (enemy.Target - position).sqrMagnitude > 9f ? enemy.Target : Vector3.Lerp(position, enemy.Target, t);
            }
        }
    }

    internal static class EnemyCopies
    {
        // UnitObject.ClearPaths also moves the unit; a copy only has to forget where it was going.
        public static void ClearPathsQuietly(this UnitObject unit)
        {
            unit.pathToFollow = null;
            unit.speed = unit.vx = unit.vy = unit.moveVX = unit.moveVY = 0f;
            unit.knockBackVX = unit.knockBackVY = unit.seperatorVX = unit.seperatorVY = 0f;
        }
    }
}
