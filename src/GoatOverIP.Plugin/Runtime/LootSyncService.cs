using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using MMBiomeGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    /// <summary>
    /// Pickups, chests, tarot, relics and shop purchases. Exactly one game runs the native reward roll and tells the
    /// other what it dropped; the host decides who gets each item; the winner's game runs the native collect.
    /// </summary>
    public sealed partial class LootSyncService
    {
        private const float PauseSeconds = 0.25f;
        private const float FlyAwaySeconds = 1.5f;
        private const float SweepSeconds = 0.25f;
        /// <summary>No native room comes near this many loose items; a peer announcing more is broken.</summary>
        private const int MaxItems = 4000;

        private sealed class Entry
        {
            public int Id;
            public LootItem Item;
            public WeaponRoomScope Scope;
            /// <summary>Null while the item lies in a place this game has not loaded.</summary>
            public GameObject Obj;
            public PickUp Body;
            public BlackSoul Soul;
            public Interaction Interaction;
            public int Frame;
            /// <summary>This game's native code spawned it.</summary>
            public bool Mine;
            /// <summary>The partner's game spawns the real one.</summary>
            public bool Phantom;
            public Vector3 Scale;
            public bool FliesToPlayer;
            public bool Recycled;
            public bool Claimed;
            public float ClaimedAt;
            public bool ByInteraction;
            public bool Consumed;
            public float HeldSince;
            public float HeldAt;
            public float ResumeAt;
            public bool Departing;
            public float DepartUntil;
            public LootNative.PickUpSettings Settings;
            /// <summary>Switched off while the item waits at a player.</summary>
            public List<Renderer> Unseen;
            public float UnseenUntil;

            public bool IsHere => Obj != null && Obj.activeInHierarchy;
        }

        private struct DamageFrame
        {
            public Health Victim;
            public GameObject Attacker;
            public Health.Team Team;
        }

        private static readonly Action<BlackSoul, PlayerFarming> CollectSoul =
            AccessTools.MethodDelegate<Action<BlackSoul, PlayerFarming>>(AccessTools.Method(typeof(BlackSoul), "CollectMe"));

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        private readonly LootLedger _ledger = new LootLedger();
        private readonly Dictionary<int, Entry> _byId = new Dictionary<int, Entry>();
        private readonly Dictionary<GameObject, Entry> _byObject = new Dictionary<GameObject, Entry>();
        // Spawned this frame; their spawner is still configuring them.
        private readonly List<Entry> _fresh = new List<Entry>();
        private readonly List<Entry> _outbox = new List<Entry>();
        private readonly List<Entry> _work = new List<Entry>();
        private readonly List<LootItem> _batch = new List<LootItem>();
        private readonly List<DamageFrame> _damage = new List<DamageFrame>();

        private int _worldDepth;
        private int _cosmeticDepth;
        private bool _replicating;
        private Interaction _executing;
        private WeaponRoomScope? _sentScope;
        private WeaponRoomScope? _partnerScope;
        private float _nextSweepAt;

        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private byte PartnerId => Host ? ProtocolConstants.FirstClientPlayerId : ProtocolConstants.HostPlayerId;
        private byte LocalId => Host ? ProtocolConstants.HostPlayerId : ProtocolConstants.FirstClientPlayerId;
        private PlayerFarming Avatar => _runtime.RemotePlayers.RemotePlayer;

        // LocalPlayer briefly falls back to the Lamb while the client's Goat is still spawning.
        private PlayerFarming Local
        {
            get
            {
                PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
                return local != null && local.isLamb == _runtime.Session.LocalIsLamb ? local : null;
            }
        }

        public LootSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        private static bool TryGetScope(out WeaponRoomScope scope)
        {
            if (WeaponSyncService.TryGetScope(out scope)) return true;
            // A dungeon that has not placed its first room yet is nowhere.
            if (BiomeGenerator.Instance != null || PlayerFarming.Instance == null) return false;
            scope = new WeaponRoomScope(new WeaponRunScope((int)PlayerFarming.Location, 0, 0), 0, 0);
            return true;
        }

        private bool PartnerHere =>
            _partnerScope.HasValue && TryGetScope(out WeaponRoomScope scope) && _partnerScope.Value.Equals(scope);

        private bool IsHere(WeaponRoomScope scope) => TryGetScope(out WeaponRoomScope current) && current.Equals(scope);

        private bool AvatarIsHere => Avatar != null && Avatar.gameObject.activeInHierarchy;

        // ---------------- LIFECYCLE ----------------

        // Every frame while both players are in game.
        public void Tick()
        {
            if (TryGetScope(out WeaponRoomScope scope) && (!_sentScope.HasValue || !_sentScope.Value.Equals(scope)))
            {
                _sentScope = scope;
                _send(LootPackets.BuildEnter(scope), DeliveryMode.ReliableOrdered);
            }

            AnnounceFresh();
            FlushOutbox();
            UpdateEntries();
            TickPlaces();
            TickPlayers();
        }

        public void Handle(NetReader r)
        {
            LootMessage message = (LootMessage)r.ReadByte();
            if (!LootPackets.IsForRole(message, Host))
            {
                _log.Warn($"[LOOT] Ignored {message}: wrong direction.");
                return;
            }

            switch (message)
            {
                case LootMessage.Enter: HandleEnter(WeaponRoomScope.ReadFrom(r)); break;
                case LootMessage.Spawn: HandleSpawn(WeaponRoomScope.ReadFrom(r), LootPackets.ReadItems(r)); break;
                case LootMessage.Claim: HostHandleClaim(r.ReadInt32()); break;
                case LootMessage.ClaimResult: ClientHandleResult(r.ReadInt32(), (LootOutcome)r.ReadByte()); break;
                case LootMessage.Taken: HandleTaken(r.ReadInt32()); break;
                case LootMessage.Gone: HandleGone(r.ReadInt32()); break;
                case LootMessage.Magnet: HandleMagnet(r.ReadInt32()); break;
                case LootMessage.Settled: _ledger.Settle(r.ReadInt32()); break;
                case LootMessage.PlaceClaim: HostHandlePlaceClaim(LootPlaceClaim.ReadFrom(r)); break;
                case LootMessage.PlaceResult: ClientHandlePlaceResult(r.ReadInt32(), (LootOutcome)r.ReadByte()); break;
                case LootMessage.PlaceTaken: HandlePlaceTaken(WeaponRoomScope.ReadFrom(r), LootPlace.ReadFrom(r)); break;
                case LootMessage.ChestOpened: ClientHandleChest(ChestOpening.ReadFrom(r)); break;
                case LootMessage.ShopSlot:
                    HandleShopSlot(WeaponRoomScope.ReadFrom(r), LootPlace.ReadFrom(r), r.ReadInt32(), ShopSlotState.ReadFrom(r));
                    break;
                case LootMessage.Gamble:
                    HandleGamble(WeaponRoomScope.ReadFrom(r), LootPlace.ReadFrom(r), LootPackets.ReadGambleState(r));
                    break;
                case LootMessage.Trinkets: HandleTrinkets(LootPackets.ReadCards(r), LootPackets.ReadCards(r)); break;
                case LootMessage.TrinketGift: HandleTrinketGift(new LootCard(r.ReadInt32(), r.ReadInt32())); break;
                case LootMessage.RelicUsed: HandleRelicUsed(RelicUse.ReadFrom(r)); break;
                case LootMessage.RelicEnemy: HandleRelicEnemy(WeaponRoomScope.ReadFrom(r), r.ReadBool()); break;
            }
        }

        // Host only: the partner just joined or asked for a full refresh.
        public void Resync()
        {
            if (!Host) return;
            _sentScope = null;
            _sentTrinkets = false;
        }

        // A single-mode scene load replaced every scene object.
        public void LeaveScene()
        {
            foreach (Entry entry in new List<Entry>(_byId.Values))
            {
                // A partner who stayed behind may still pick these up, and the host keeps deciding about them.
                if (Host && !entry.Consumed && entry.Id != 0) Detach(entry);
                else _byId.Remove(entry.Id);
            }
            _byObject.Clear();
            _fresh.Clear();
            _outbox.Clear();
            _damage.Clear();
            _worldDepth = 0;
            _cosmeticDepth = 0;
            _executing = null;
            _sentScope = null;
            LeavePlaces();
            LeavePlayers();
        }

        // Disconnected.
        public void Reset()
        {
            List<LootItem> owed = _ledger.Disconnect();
            if (Host)
            {
                // The partner left between winning an item and banking it.
                foreach (LootItem item in owed)
                {
                    Inventory.AddItem((InventoryItem.ITEM_TYPE)item.Type, item.Quantity);
                    _log.Info($"[LOOT] Partner left before banking {item.Quantity}x{(InventoryItem.ITEM_TYPE)item.Type}; the host keeps it.");
                }
            }

            foreach (Entry entry in new List<Entry>(_byObject.Values))
            {
                if (entry.Obj == null) continue;
                if (entry.Phantom || entry.Departing) Discard(entry);
                else if (entry.Body != null && entry.ResumeAt > 0f) entry.Body.CanBePickedUp = true;
            }
            _byId.Clear();
            _byObject.Clear();
            _fresh.Clear();
            _outbox.Clear();
            _sentScope = null;
            _partnerScope = null;
            ResetPlaces();
            ResetPlayers();
        }

        // ---------------- WHO SPAWNS (LootPatches) ----------------

        /// <summary>Everything dropped until EndDamage belongs to this hit.</summary>
        public void BeginDamage(Health victim, GameObject attacker) =>
            _damage.Add(new DamageFrame { Victim = victim, Attacker = attacker, Team = victim.team });

        public void EndDamage()
        {
            if (_damage.Count > 0) _damage.RemoveAt(_damage.Count - 1);
        }

        /// <summary>Rewards of the room itself, rolled by both games: chests, bosses, doors. Only the host's exist.</summary>
        public void BeginWorldSpawn() => _worldDepth++;

        public void EndWorldSpawn()
        {
            if (_worldDepth > 0) _worldDepth--;
        }

        /// <summary>Props of a cutscene both games play for themselves.</summary>
        public void BeginCosmeticSpawn() => _cosmeticDepth++;

        public void EndCosmeticSpawn()
        {
            if (_cosmeticDepth > 0) _cosmeticDepth--;
        }

        /// <summary>True while whatever native code spawns now is also spawned, for real, by the partner's game.</summary>
        public bool PartnerSpawnsThis
        {
            get
            {
                if (!Connected || !PartnerHere) return false;
                if (_damage.Count > 0) return PartnerOwnsKill(_damage[_damage.Count - 1]);
                return !Host && (_worldDepth > 0 || _runtime.CutsceneSync.SuppressClientWorldEffects);
            }
        }

        /// <summary>As above, for payments a broken prop makes straight into the inventory.</summary>
        public bool PartnerPaysThisBreak =>
            _damage.Count > 0 && _damage[_damage.Count - 1].Team != Health.Team.Team2
            && !(_damage[_damage.Count - 1].Victim is HealthPlayer) && PartnerSpawnsThis;

        /// <summary>The weapon hidden in a devotion shrine goes to whoever broke it; when the shrine rebuilds itself it is the host's.</summary>
        public bool PartnerFindsShrineWeapon =>
            _damage.Count > 0 ? PartnerPaysThisBreak : !Host && Connected && PartnerHere;

        private bool PartnerOwnsKill(in DamageFrame frame)
        {
            // Enemies die by the host's word, whoever struck last.
            if (frame.Team == Health.Team.Team2) return !Host;
            if (frame.Victim is HealthPlayer) return _runtime.RemotePlayers.IsRemotePlayer(frame.Victim.GetComponent<PlayerFarming>());
            PlayerFarming killer = FindPlayer(frame.Attacker);
            return killer != null ? _runtime.RemotePlayers.IsRemotePlayer(killer) : !Host;
        }

        private static PlayerFarming FindPlayer(GameObject attacker)
        {
            if (attacker == null) return null;
            PlayerFarming player = attacker.GetComponent<PlayerFarming>();
            if (player != null) return player;
            GameObject owner = Health.GetSpellOwner(attacker);
            return owner != null ? owner.GetComponent<PlayerFarming>() : null;
        }

        public void OnPickUpEnabled(PickUp body) => OnItemEnabled(body.gameObject, body, null);

        public void OnSoulEnabled(BlackSoul soul) => OnItemEnabled(soul.gameObject, null, soul);

        private void OnItemEnabled(GameObject obj, PickUp body, BlackSoul soul)
        {
            if (_replicating || _cosmeticDepth > 0 || !Connected) return;
            if (_byObject.TryGetValue(obj, out Entry known))
            {
                // Only its room was switched off and on again.
                if (!known.Recycled) return;
                if (known.Id != 0) Vanished(known);
                else Drop(known);
            }
            if (!TryGetScope(out WeaponRoomScope scope)) return;
            Entry entry = new Entry
            {
                Obj = obj,
                Body = body,
                Soul = soul,
                Scope = scope,
                Mine = true,
                Frame = Time.frameCount,
                Phantom = PartnerSpawnsThis || SpawnsRelicLoot(body)
            };
            // Native spawners go on configuring what they get back, so it has to exist until they are done.
            entry.Scale = obj.transform.localScale;
            if (entry.Phantom && body != null) obj.transform.localScale = Vector3.zero;
            _byObject[obj] = entry;
            _fresh.Add(entry);
        }

        public void OnItemDisabled(GameObject obj)
        {
            if (_byObject.TryGetValue(obj, out Entry entry) && !ObjectPool.IsSpawned(obj)) entry.Recycled = true;
        }

        /// <summary>The spawner sends this item flying to a player; its copy has to do the same.</summary>
        public void OnMagnetCalled(Interaction item)
        {
            if (_replicating || !_byObject.TryGetValue(item.gameObject, out Entry entry) || entry.Phantom) return;
            entry.FliesToPlayer = true;
            if (entry.Id == 0) return;
            entry.Item.Flags |= LootFlags.FliesToPlayer;
            FlushOutbox();
            _send(LootPackets.BuildItem(LootMessage.Magnet, entry.Id), DeliveryMode.ReliableOrdered);
        }

        /// <summary>A lore stone that opens itself reads its text to the player here; nothing is left for the partner.</summary>
        public void OnLoreStarted(LoreStone stone)
        {
            if (!_byObject.TryGetValue(stone.gameObject, out Entry entry) || entry.Consumed || entry.Phantom) return;
            entry.Consumed = true;
            if (entry.Id == 0) return;
            _ledger.Close(entry.Id);
            FlushOutbox();
            _send(LootPackets.BuildItem(LootMessage.Gone, entry.Id), DeliveryMode.ReliableOrdered);
        }

        // ---------------- ANNOUNCING ----------------

        private void AnnounceFresh()
        {
            if (_fresh.Count == 0) return;
            int frame = Time.frameCount;
            for (int i = 0; i < _fresh.Count; i++)
            {
                Entry entry = _fresh[i];
                if (entry.Frame == frame) continue;
                _fresh.RemoveAt(i--);
                if (entry.Recycled || entry.Consumed || entry.Obj == null) Drop(entry);
                else if (entry.Phantom && IsPartOfRoom(entry))
                {
                    entry.Obj.transform.localScale = entry.Scale;
                    Untrack(entry);
                }
                else if (entry.Phantom) Discard(entry);
                else if (entry.Id == 0) Announce(entry);
            }
        }

        // Nobody dropped it: it came with the room, such as the free cards on their table, and was only switched on now. Each game has
        // its own, and the partner never sends one (see Announce). Loose drops pay by themselves, so those never stay twice. Asked a frame later, when a dropped one is known to its pool.
        private static bool IsPartOfRoom(Entry entry) =>
            entry.Body != null && entry.Obj.GetComponent<Interaction>() != null && !ObjectPool.IsSpawned(entry.Obj);

        /// <summary>Gives the item its id and queues it for the partner. False when it only means something to this game.</summary>
        private bool Announce(Entry entry)
        {
            string prefab = string.Empty;
            if (entry.Soul != null)
            {
                if (entry.Soul.Sin || entry.Soul.Delta == 0) return Untrack(entry);
            }
            else
            {
                entry.Interaction = entry.Obj.GetComponent<Interaction>();
                if (!entry.Body.AddToInventory && entry.Interaction == null) return Untrack(entry);
                prefab = LootNative.PrefabPath(entry.Obj);
                if (prefab == null) return Untrack(entry);
            }

            entry.Id = _ledger.NextId(Host);
            _ledger.Add(entry.Id);
            entry.Item = entry.Soul != null
                ? LootNative.Read(entry.Id, entry.Soul)
                : LootNative.Read(entry.Id, prefab, entry.Body, entry.Interaction, entry.FliesToPlayer);
            _byId[entry.Id] = entry;
            // The host remembers items nobody else sees yet and lists them when the partner walks in.
            if (!Host || PartnerHere) _outbox.Add(entry);
            return true;
        }

        private bool Untrack(Entry entry)
        {
            _byObject.Remove(entry.Obj);
            return false;
        }

        private void FlushOutbox()
        {
            if (_outbox.Count == 0) return;
            int start = 0;
            while (start < _outbox.Count)
            {
                WeaponRoomScope scope = _outbox[start].Scope;
                _batch.Clear();
                int end = start;
                while (end < _outbox.Count && _batch.Count < LootPackets.MaxBatch && _outbox[end].Scope.Equals(scope)) _batch.Add(_outbox[end++].Item);
                _send(LootPackets.BuildSpawn(scope, _batch, 0, _batch.Count), DeliveryMode.ReliableOrdered);
                start = end;
            }
            _outbox.Clear();
        }

        private void HandleEnter(WeaponRoomScope scope)
        {
            _partnerScope = scope;
            // Nobody can reach what was left behind anymore.
            foreach (Entry entry in new List<Entry>(_byId.Values))
            {
                if (entry.Obj == null && !entry.Scope.Equals(scope) && !IsHere(entry.Scope)) Close(entry);
            }

            if (IsHere(scope))
            {
                for (int i = 0; i < PickUp.PickUps.Count; i++) Adopt(PickUp.PickUps[i], null, scope);
                for (int i = 0; i < BlackSoulUpdater.BlackSouls.Count; i++) Adopt(null, BlackSoulUpdater.BlackSouls[i], scope);
                DescribePlaces(scope);
            }
            FlushOutbox();
            foreach (Entry entry in _byId.Values)
            {
                if (entry.Consumed || !entry.Scope.Equals(scope)) continue;
                Refresh(entry);
                _outbox.Add(entry);
            }
            FlushOutbox();
            _sentTrinkets = false;
        }

        // Items lying around since before the partner joined.
        private void Adopt(PickUp body, BlackSoul soul, WeaponRoomScope scope)
        {
            Component item = body != null ? body : (Component)soul;
            if (item == null || _byObject.ContainsKey(item.gameObject)) return;
            Entry entry = new Entry { Obj = item.gameObject, Body = body, Soul = soul, Scope = scope, Mine = true };
            _byObject[entry.Obj] = entry;
            Announce(entry);
        }

        // It has rolled to a stop somewhere else since it was first announced.
        private static void Refresh(Entry entry)
        {
            if (entry.Obj == null) return;
            Vector3 position = entry.Obj.transform.position;
            entry.Item.X = position.x;
            entry.Item.Y = position.y;
            entry.Item.Z = position.z;
            entry.Item.Speed = 0f;
            entry.Item.MagnetDistance = entry.Body != null ? entry.Body.MagnetDistance : entry.Soul.magnetiseDistance;
        }

        private void HandleSpawn(WeaponRoomScope scope, LootItem[] items)
        {
            bool here = IsHere(scope);
            for (int i = 0; i < items.Length; i++)
            {
                LootItem item = items[i];
                if (!_ledger.MayAnnounce(item.Id, senderIsHost: !Host) || _byId.Count >= MaxItems)
                {
                    _log.Warn($"[LOOT] Refused item {item.Id} from the partner.");
                    continue;
                }
                if (_ledger.IsClosed(item.Id)) continue;
                _ledger.Add(item.Id);
                if (_byId.TryGetValue(item.Id, out Entry known) && known.Obj != null) continue;

                // The client is told again when it walks in; the host has to be able to give it away meanwhile.
                if (!here && !Host) continue;
                Entry entry = new Entry { Id = item.Id, Item = item, Scope = scope };
                _byId[item.Id] = entry;
                if (here) Instantiate(entry);
            }
        }

        private void Instantiate(Entry entry)
        {
            _replicating = true;
            try
            {
                if (LootNative.Spawn(entry.Item, obj => Bind(entry, obj))) return;
            }
            finally
            {
                _replicating = false;
            }
            _log.Warn($"[LOOT] Cannot show item {entry.Id} ({entry.Item.Prefab}).");
        }

        private void Bind(Entry entry, GameObject obj)
        {
            if (obj == null) return;
            // A prefab that had to be loaded first arrives outside Instantiate and registered itself like a local spawn.
            if (_byObject.TryGetValue(obj, out Entry own) && own != entry)
            {
                if (own.Id != 0) Vanished(own);
                else Drop(own);
            }
            entry.Obj = obj;
            entry.Body = obj.GetComponent<PickUp>();
            entry.Soul = obj.GetComponent<BlackSoul>();
            entry.Interaction = obj.GetComponent<Interaction>();
            _byObject[obj] = entry;
            if (entry.Body == null && entry.Soul == null || _ledger.IsClosed(entry.Id))
            {
                Discard(entry);
                return;
            }
            bool nested = _replicating;
            _replicating = true;
            try
            {
                if (entry.Body != null) LootNative.Configure(entry.Body, entry.Interaction, entry.Item);
            }
            finally
            {
                _replicating = nested;
            }
        }

        private void HandleMagnet(int id)
        {
            if (!_byId.TryGetValue(id, out Entry entry)) return;
            entry.Item.Flags |= LootFlags.FliesToPlayer;
            if (!entry.IsHere || entry.Interaction == null) return;
            _replicating = true;
            try { LootNative.FlyToPlayer(entry.Interaction); }
            finally { _replicating = false; }
        }

        // ---------------- COLLECTING ----------------

        /// <summary>A pickup of this player is paying out. Only the collector's game does that, also in the middle of a shared scene.</summary>
        internal int Paying;

        /// <summary>Runs before a pickup pays out. False stops the native collect for now.</summary>
        public bool BeforeCollect(PickUp body, out bool showOnly)
        {
            showOnly = false;
            if (!Connected) return true;
            PlayerFarming taker = body.Player != null ? body.Player.GetComponent<PlayerFarming>() : null;
            bool remote = taker != null && _runtime.RemotePlayers.IsRemotePlayer(taker);
            if (!_byObject.TryGetValue(body.gameObject, out Entry entry) || !Ensure(entry))
            {
                // Placed by the scene itself: each game has its own, and only its collector's game pays.
                showOnly = remote && body.AddToInventory;
                return true;
            }
            if (entry.Consumed && !entry.Departing) return true;
            if (entry.Phantom) return false;
            if (entry.Departing)
            {
                body.CanBePickedUp = false;
                entry.DepartUntil = 0f;
                return false;
            }
            if (remote)
            {
                Hold(entry);
                Pause(entry);
                return false;
            }
            if (entry.Interaction != null && entry.Interaction.state == null && Local != null) entry.Interaction.state = Local.state;
            if (TryTake(entry, byInteraction: false)) return true;
            Pause(entry);
            return false;
        }

        /// <summary>As above for a fervour orb.</summary>
        public bool BeforeCollectSoul(BlackSoul soul, PlayerFarming taker)
        {
            if (!Connected) return true;
            bool remote = taker != null && _runtime.RemotePlayers.IsRemotePlayer(taker);
            if (!_byObject.TryGetValue(soul.gameObject, out Entry entry) || !Ensure(entry)) return !remote;
            if (entry.Consumed) return true;
            if (entry.Phantom) return false;
            if (!remote) return TryTake(entry, byInteraction: false);
            Hold(entry);
            return false;
        }

        // Collected in the very frame it appeared.
        private bool Ensure(Entry entry) => entry.Id != 0 || entry.Phantom || Announce(entry);

        private static void Hold(Entry entry)
        {
            float now = Time.unscaledTime;
            if (entry.HeldSince == 0f || now - entry.HeldAt > 0.6f) entry.HeldSince = now;
            entry.HeldAt = now;
        }

        // The native pickup asks again every physics step.
        private static void Pause(Entry entry)
        {
            if (entry.Body == null) return;
            entry.Body.CanBePickedUp = false;
            entry.ResumeAt = Time.unscaledTime + PauseSeconds;
            // It has reached a player and only waits for the word who gets it. Its magnet goes on meanwhile and would swing it
            // to and fro around them, so it is gone from sight, as after a normal pickup.
            entry.UnseenUntil = entry.ResumeAt + PauseSeconds;
            if (entry.Unseen != null || entry.Body.child == null) return;
            entry.Unseen = new List<Renderer>();
            foreach (Renderer part in entry.Body.GetComponentsInChildren<Renderer>(false))
            {
                part.forceRenderingOff = true;
                entry.Unseen.Add(part);
            }
        }

        // The other one got it, nobody did, or the object goes back to the pool.
        private static void Show(Entry entry)
        {
            if (entry.Unseen == null) return;
            foreach (Renderer part in entry.Unseen) if (part != null) part.forceRenderingOff = false;
            entry.Unseen = null;
        }

        /// <summary>True when the local player may have it right now. The client has to ask first and collects when the answer arrives.</summary>
        private bool TryTake(Entry entry, bool byInteraction)
        {
            if (entry.Consumed) return false;
            if (Host)
            {
                if (_ledger.Take(entry.Id) != LootOutcome.Granted) return false;
                entry.Consumed = true;
                FlushOutbox();
                _send(LootPackets.BuildItem(LootMessage.Taken, entry.Id), DeliveryMode.ReliableOrdered);
                return true;
            }
            if (entry.Claimed && Time.unscaledTime - entry.ClaimedAt < LootRules.ClaimTimeoutSeconds) return false;
            entry.Claimed = true;
            entry.ClaimedAt = Time.unscaledTime;
            entry.ByInteraction = byInteraction;
            FlushOutbox();
            _send(LootPackets.BuildItem(LootMessage.Claim, entry.Id), DeliveryMode.ReliableOrdered);
            return false;
        }

        private void HostHandleClaim(int id)
        {
            LootOutcome outcome;
            if (!_byId.TryGetValue(id, out Entry entry)) outcome = _ledger.IsClosed(id) ? LootOutcome.AlreadyTaken : LootOutcome.Unknown;
            else if (!IsInReach(entry)) outcome = LootOutcome.TooFar;
            else outcome = _ledger.Take(id);
            if (outcome == LootOutcome.Granted) GiveToPartner(entry);
            else _send(LootPackets.BuildResult(LootMessage.ClaimResult, id, outcome), DeliveryMode.ReliableOrdered);
        }

        private bool IsInReach(Entry entry)
        {
            if (!entry.IsHere || !AvatarIsHere) return true;
            // A cleared chest widens every magnet in the room.
            float magnet = entry.Body != null ? entry.Body.MagnetDistance : entry.Soul.magnetiseDistance;
            return LootRules.InReach(Vector2.Distance(entry.Obj.transform.position, Avatar.transform.position), magnet);
        }

        private void GiveToPartner(Entry entry)
        {
            if (Banks(entry)) _ledger.Owe(entry.Item);
            _send(LootPackets.BuildResult(LootMessage.ClaimResult, entry.Id, LootOutcome.Granted), DeliveryMode.ReliableOrdered);
            Depart(entry);
        }

        // Paid by PickMeUp itself; an item with its own interaction pays through that instead.
        private static bool Banks(Entry entry) =>
            !entry.Item.IsSoul && entry.Item.Has(LootFlags.AddToInventory) && !entry.Item.Has(LootFlags.HasInteraction);

        private void ClientHandleResult(int id, LootOutcome outcome)
        {
            if (!_byId.TryGetValue(id, out Entry entry))
            {
                if (outcome == LootOutcome.Granted) _log.Warn($"[LOOT] Granted item {id} is not here anymore.");
                return;
            }
            entry.Claimed = false;
            switch (outcome)
            {
                case LootOutcome.Granted:
                    _ledger.Close(id);
                    CollectGranted(entry);
                    break;
                case LootOutcome.AlreadyTaken:
                    _ledger.Close(id);
                    Discard(entry);
                    break;
                case LootOutcome.Unknown:
                    if (entry.Mine)
                    {
                        // The host forgot it while we were somewhere it is not.
                        _outbox.Add(entry);
                        FlushOutbox();
                    }
                    else
                    {
                        Discard(entry);
                    }
                    break;
            }
        }

        private void CollectGranted(Entry entry)
        {
            if (entry.Consumed) return;
            entry.Consumed = true;
            PlayerFarming local = Local;
            if (local != null && entry.IsHere)
            {
                if (entry.Soul != null)
                {
                    local.CanPickupBlackSoul = true;
                    CollectSoul(entry.Soul, local);
                }
                else if (entry.ByInteraction && entry.Interaction != null)
                {
                    RunNative(entry.Interaction, () => entry.Interaction.OnInteract(local.state));
                }
                else
                {
                    if (entry.Interaction != null && entry.Interaction.state == null) entry.Interaction.state = local.state;
                    entry.Body.Player = local.gameObject;
                    entry.Body.CanBePickedUp = true;
                    entry.Body.PickMeUp();
                }
            }
            else if (entry.Item.IsSoul)
            {
                if (local != null) local.GetBlackSoul(entry.Item.Quantity, entry.Item.Has(LootFlags.GiveXp));
                Drop(entry);
            }
            else if (Banks(entry))
            {
                Paying++;
                try { Inventory.AddItem((InventoryItem.ITEM_TYPE)entry.Item.Type, entry.Item.Quantity); }
                finally { Paying--; }
                Drop(entry);
            }
            else
            {
                _log.Warn($"[LOOT] Item {entry.Id} ({entry.Item.Prefab}) was granted after its room closed.");
                Drop(entry);
            }
            if (Banks(entry)) _send(LootPackets.BuildItem(LootMessage.Settled, entry.Id), DeliveryMode.ReliableOrdered);
        }

        private void HandleTaken(int id)
        {
            _ledger.Close(id);
            if (_byId.TryGetValue(id, out Entry entry) && !entry.Consumed) Depart(entry);
        }

        private void HandleGone(int id)
        {
            // The client can only withdraw what it spawned.
            if (Host && id > 0) return;
            _ledger.Close(id);
            if (_byId.TryGetValue(id, out Entry entry) && !entry.Consumed) Discard(entry);
        }

        // ---------------- THE PARTNER TOOK IT ----------------

        private void Depart(Entry entry)
        {
            // One that waited at the partner is already where it would fly to.
            bool arrived = entry.Unseen != null && AvatarIsHere && entry.IsHere &&
                Vector2.Distance(entry.Obj.transform.position, Avatar.transform.position) < 1f;
            entry.Consumed = true;
            entry.Claimed = false;
            Show(entry);
            if (!entry.IsHere)
            {
                Discard(entry);
                return;
            }
            if (entry.Soul != null)
            {
                BiomeConstants.Instance.EmitPickUpVFX(entry.Soul.BounceChild.transform.position, "StarBurst_4");
                Discard(entry);
                return;
            }
            if (arrived || entry.Interaction != null || !AvatarIsHere || !entry.Body.enabled)
            {
                FinishDeparture(entry);
                return;
            }
            entry.Departing = true;
            entry.DepartUntil = Time.unscaledTime + FlyAwaySeconds;
            entry.Settings = LootNative.PickUpSettings.Of(entry.Body);
            entry.Body.PlayerOverride = true;
            entry.Body.Player = Avatar.gameObject;
            entry.Body.MagnetToPlayer = true;
            entry.Body.MagnetDistance = float.MaxValue;
            entry.Body.CanBePickedUp = true;
        }

        private void FinishDeparture(Entry entry)
        {
            AudioManager.Instance.PlayOneShot("event:/player/collect_black_soul", entry.Obj);
            if (entry.Body.EmitPickUpFX) BiomeConstants.Instance.EmitPickUpVFX(entry.Body.child.transform.position);
            entry.Body.PickedUp();
            if (entry.Interaction != null && LootNative.OneShots.TryGetValue(entry.Interaction.GetType(), out LootNative.OneShot rule))
            {
                Interaction interaction = entry.Interaction;
                Drop(entry);
                RunNative(interaction, () => rule.Retire(interaction));
                return;
            }
            Discard(entry);
        }

        // ---------------- BOOKKEEPING ----------------

        private void UpdateEntries()
        {
            float now = Time.unscaledTime;
            bool sweep = now >= _nextSweepAt;
            if (sweep) _nextSweepAt = now + SweepSeconds;

            _work.Clear();
            foreach (Entry entry in _byId.Values)
            {
                if (entry.Departing || entry.ResumeAt > 0f || entry.HeldSince > 0f || entry.Unseen != null || sweep && entry.Obj is object) _work.Add(entry);
            }
            for (int i = 0; i < _work.Count; i++)
            {
                Entry entry = _work[i];
                if (entry.Obj == null || entry.Recycled || !ObjectPool.IsSpawned(entry.Obj))
                {
                    Vanished(entry);
                    continue;
                }
                if (entry.Departing)
                {
                    if (now >= entry.DepartUntil) FinishDeparture(entry);
                    continue;
                }
                if (entry.ResumeAt > 0f && now >= entry.ResumeAt)
                {
                    entry.ResumeAt = 0f;
                    if (entry.Body != null && !entry.Consumed) entry.Body.CanBePickedUp = true;
                }
                if (entry.Unseen != null && now > entry.UnseenUntil) Show(entry);
                if (entry.HeldSince <= 0f || entry.Consumed) continue;
                if (now - entry.HeldAt > LootRules.YieldSeconds)
                {
                    entry.HeldSince = 0f;
                }
                else if (Host && now - entry.HeldSince > LootRules.YieldSeconds && _ledger.Take(entry.Id) == LootOutcome.Granted)
                {
                    // It lies at the partner's feet here, while over there it may be waiting at ours.
                    GiveToPartner(entry);
                }
            }
            _work.Clear();
        }

        // Its object is gone. Collected here, or timed out, stolen by a critter, swept away with its room.
        private void Vanished(Entry entry)
        {
            if (entry.Consumed)
            {
                Drop(entry);
                return;
            }
            if (entry.Claimed)
            {
                // The answer is on its way; if it is ours it is paid out without the object.
                Detach(entry);
                return;
            }
            if (entry.Item.IsSoul)
            {
                // An orb dissolves as soon as nobody here can use it, which says nothing about the partner.
                if (Host) Detach(entry);
                else Drop(entry);
                return;
            }
            if (Host || entry.Mine)
            {
                _ledger.Close(entry.Id);
                _send(LootPackets.BuildItem(LootMessage.Gone, entry.Id), DeliveryMode.ReliableOrdered);
            }
            Drop(entry);
        }

        private void Detach(Entry entry)
        {
            Show(entry);
            if (entry.Obj is object) _byObject.Remove(entry.Obj);
            entry.Obj = null;
            entry.Body = null;
            entry.Soul = null;
            entry.Interaction = null;
            entry.Recycled = false;
            entry.Departing = false;
            entry.HeldSince = 0f;
            entry.ResumeAt = 0f;
        }

        private void Drop(Entry entry)
        {
            Show(entry);
            _fresh.Remove(entry);
            _outbox.Remove(entry);
            if (entry.Id != 0) _byId.Remove(entry.Id);
            if (entry.Obj is object && _byObject.TryGetValue(entry.Obj, out Entry current) && current == entry) _byObject.Remove(entry.Obj);
        }

        private void Close(Entry entry)
        {
            _ledger.Close(entry.Id);
            Drop(entry);
        }

        /// <summary>Removes the object without anybody collecting it.</summary>
        private void Discard(Entry entry)
        {
            Show(entry);
            entry.Consumed = true;
            GameObject obj = entry.Obj;
            if (obj != null)
            {
                if (entry.Soul != null)
                {
                    entry.Soul.Delta = 1;
                    entry.Soul.DisableMe();
                }
                else if (entry.Phantom || entry.Interaction != null || entry.Body == null)
                {
                    // Rooms wait for some rewards to turn null, and a phantom still carries its spawner's settings.
                    ObjectPool.instance.spawnedObjects.Remove(obj);
                    UnityEngine.Object.Destroy(obj);
                }
                else
                {
                    if (entry.Departing) entry.Settings.Restore(entry.Body);
                    else entry.Body.CanBePickedUp = true;
                    obj.Recycle();
                }
            }
            Drop(entry);
        }

        private void RunNative(Interaction target, Action action)
        {
            Interaction outer = _executing;
            _executing = target;
            try { action(); }
            finally { _executing = outer; }
        }
    }
}
