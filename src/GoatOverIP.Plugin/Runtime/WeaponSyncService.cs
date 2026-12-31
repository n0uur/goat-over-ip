using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    /// <summary>
    /// Shares vanilla's weapon, curse and relic podiums between both games. The host rolls every offer and decides
    /// who gets it; each player then runs the native pick-up for themselves while the partner's game replays it.
    /// </summary>
    public sealed class WeaponSyncService
    {
        private const float ClaimTimeoutSeconds = 4f;
        private const float RequestIntervalSeconds = 1f;
        private const float BindRetrySeconds = 0.5f;

        private sealed class PodiumEntry
        {
            public Interaction_WeaponSelectionPodium Podium;
            public GenerateRoom Room;
            public string Path;
            public Vector3 Position;
            public int Id;
            // Client: last offer applied from the host.
            public WeaponOffer Offer;
        }

        private sealed class DropEntry
        {
            public Interaction_WeaponPickUp Pickup;
            public GenerateRoom Room;
            public int Id;
            public int ClientToken;
            public bool Consumed;
        }

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        private readonly List<PodiumEntry> _podiums = new List<PodiumEntry>();
        private readonly List<DropEntry> _drops = new List<DropEntry>();
        private readonly WeaponOfferBook _book = new WeaponOfferBook();
        private readonly List<WeaponOffer> _candidates = new List<WeaponOffer>();
        private int _nextId = 1;
        // Random start, so a rejoining client never reuses a token the host still remembers.
        private int _nextClientToken = UnityEngine.Random.Range(1, int.MaxValue / 2);

        private bool _stateDirty;
        private WeaponRoomScope? _lastHostScope;
        private int _sentWeaponLevel;
        private int _sentCurseLevel;
        private WeaponRoomState _state;
        private float _nextRequestAt;
        private float _nextBindAt;
        private int _unboundOffers;

        private int _nextClaimId = 1;
        private int _pendingClaimId;
        private float _claimExpiresAt;

        private WeaponRunScope? _sentScope;
        private WeaponLoadout _sentLoadout;
        private WeaponRunScope? _partnerScope;
        private WeaponLoadout _partnerLoadout;
        private double _partnerActiveAt;
        // Not seen armed since they arrived.
        private bool _partnerArriving = true;
        // Host: what the partner last carried in this crusade. Whoever loses the connection gets it back.
        private WeaponLoadout? _partnerGear;

        // The podium or pickup whose native OnInteract we are inside of.
        private Interaction _executing;
        private bool _spawningDrop;
        private bool _doorsHeldForPartner;
        private bool _weaponSpawnHeld;
        private string _lastSummary;
        private float _nextSummaryAt;

        public WeaponSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        /// <summary>True while a partner's pick is being replayed: visuals and events only, no walking or equipping.</summary>
        public bool IsReplayingPartner { get; private set; }

        /// <summary>The client never rolls offers, not even while still loading into the host's dungeon.</summary>
        public bool HostRollsOffers => _runtime.Session.IsClient;

        /// <summary>RelicType the partner carries, as far as this floor is concerned.</summary>
        public int PartnerRelic => _partnerLoadout.Relic;

        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private bool IsHost => _runtime.Session.IsHost;
        private byte PartnerId => IsHost ? ProtocolConstants.FirstClientPlayerId : ProtocolConstants.HostPlayerId;

        // LocalPlayer briefly falls back to the Lamb while the client's Goat is still spawning.
        private PlayerFarming Local
        {
            get
            {
                PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
                return local != null && local.isLamb == _runtime.Session.LocalIsLamb ? local : null;
            }
        }

        internal static bool TryGetScope(out WeaponRoomScope scope)
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (biome == null || biome.CurrentRoom == null || biome.CurrentRoom.GameObject == null)
            {
                scope = default;
                return false;
            }
            scope = new WeaponRoomScope(
                new WeaponRunScope((int)biome.DungeonLocation, biome.Seed, GameManager.CurrentDungeonFloor),
                biome.CurrentRoom.x,
                biome.CurrentRoom.y);
            return true;
        }

        private static bool InCurrentRoom(Component item, GenerateRoom room) =>
            item.gameObject.activeInHierarchy
            && (room == null || room.gameObject == BiomeGenerator.Instance.CurrentRoom.GameObject);

        // ---------------- LIFECYCLE ----------------

        public void Tick()
        {
            Purge();
            if (!TryGetScope(out WeaponRoomScope scope))
            {
                if (PlayerFarming.Location == FollowerLocation.Base) _partnerGear = null;
                return;
            }

            // Vanilla would hand an arriving Goat the Lamb's weapon or a level 1 Sword on both games. Offers and catch-up replace that.
            CoopManager.PreventWeaponSpawn = true;
            _weaponSpawnHeld = true;

            if (_pendingClaimId != 0 && Time.unscaledTime > _claimExpiresAt)
            {
                _log.Warn($"[WEAPON] Claim #{_pendingClaimId} got no answer from the host.");
                _pendingClaimId = 0;
            }

            if (IsHost) HostTick(scope);
            else ClientTick(scope);

            SendLoadoutIfChanged(scope.Run);
            ShowPartnerLoadout(scope.Run);
            if (IsHost) OfferCatchUp(scope.Run);
            LogSummary(scope);
        }

        public void Reset()
        {
            // Podiums and drops stay registered: their objects outlive a partner leaving, and dead ones are purged.
            _state = null;
            _stateDirty = false;
            _lastHostScope = null;
            _nextRequestAt = 0f;
            _nextBindAt = 0f;
            _unboundOffers = 0;
            _pendingClaimId = 0;
            _sentScope = null;
            _partnerScope = null;
            _partnerArriving = true;
            _lastSummary = null;

            if (_runtime.Session.HasRemotePlayers) return;
            if (_weaponSpawnHeld) CoopManager.PreventWeaponSpawn = false;
            _weaponSpawnHeld = false;
            if (!_doorsHeldForPartner) return;

            // The partner we kept the first room locked for is gone.
            _doorsHeldForPartner = false;
            for (int i = 0; i < _podiums.Count; i++)
            {
                if (_podiums[i].Podium != null && _podiums[i].Podium.isActiveAndEnabled)
                {
                    WeaponNative.TryToOpenDoors(_podiums[i].Podium);
                    return;
                }
            }
        }

        public void Resync()
        {
            if (!IsHost) return;
            _stateDirty = true;
            _sentScope = null;
        }

        public void Handle(NetReader reader)
        {
            WeaponMessage message = (WeaponMessage)reader.ReadByte();
            if (!WeaponPackets.IsForRole(message, IsHost))
            {
                _log.Warn($"[WEAPON] Ignored {message}: wrong direction.");
                return;
            }

            switch (message)
            {
                case WeaponMessage.StateRequest:
                    WeaponRoomScope requested = WeaponRoomScope.ReadFrom(reader);
                    // Out of scope: the client keeps asking until both games are in the same room.
                    if (TryGetScope(out WeaponRoomScope current) && current.Equals(requested)) _stateDirty = true;
                    break;
                case WeaponMessage.State:
                    _state = WeaponRoomState.ReadFrom(reader);
                    _nextBindAt = 0f;
                    break;
                case WeaponMessage.Claim:
                    HostHandleClaim(WeaponClaim.ReadFrom(reader));
                    break;
                case WeaponMessage.ClaimResult:
                    ClientHandleResult(WeaponClaimResult.ReadFrom(reader));
                    break;
                case WeaponMessage.DropCreated:
                    HostHandleDropCreated(WeaponRoomScope.ReadFrom(reader), WeaponDrop.ReadFrom(reader));
                    break;
                case WeaponMessage.Loadout:
                    HandleLoadout(WeaponRunScope.ReadFrom(reader), WeaponLoadout.ReadFrom(reader), reader.ReadBool());
                    break;
                case WeaponMessage.CatchUp:
                    ClientHandleCatchUp(WeaponRunScope.ReadFrom(reader), WeaponLoadout.ReadFrom(reader));
                    break;
            }
        }

        private void Purge()
        {
            for (int i = _podiums.Count - 1; i >= 0; i--)
            {
                if (_podiums[i].Podium != null) continue;
                if (_book.RemoveOffer(_podiums[i].Id)) _stateDirty = true;
                _podiums.RemoveAt(i);
            }
            for (int i = _drops.Count - 1; i >= 0; i--)
            {
                if (_drops[i].Pickup != null) continue;
                if (_book.RemoveDrop(_drops[i].Id)) _stateDirty = true;
                _drops.RemoveAt(i);
            }
        }

        // ---------------- NATIVE HOOKS (WeaponPatches) ----------------

        public void OnPodiumEnabled(Interaction_WeaponSelectionPodium podium)
        {
            if (FindPodium(podium) != null) return;
            Purge();
            GenerateRoom room = podium.GetComponentInParent<GenerateRoom>();
            _podiums.Add(new PodiumEntry
            {
                Podium = podium,
                Room = room,
                Path = WeaponNative.DescribePath(podium.transform, room != null ? room.transform : null),
                Position = podium.transform.position
            });
            _nextBindAt = 0f;
        }

        /// <summary>Hides the prompt on the client until the host's offer is showing and free.</summary>
        public bool IsPodiumBlocked(Interaction_WeaponSelectionPodium podium)
        {
            // A client that lost its host mid-choice is left with podiums that never got an offer.
            if (!HostRollsOffers) return !WeaponNative.HasOffer(podium);
            PodiumEntry entry = FindPodium(podium);
            return entry == null || entry.Id == 0 || !entry.Offer.IsOpen || _pendingClaimId != 0;
        }

        /// <summary>Runs before any podium OnInteract. False stops the native call.</summary>
        public bool BeginPodiumInteract(Interaction_WeaponSelectionPodium podium, out bool started)
        {
            started = false;
            // Subclasses call base.OnInteract, which is patched too.
            if (_executing == podium || !Connected) return true;
            if (!IsHost)
            {
                ClaimPodium(podium, WeaponClaimAction.TakeOffer);
                return false;
            }
            if (WeaponNative.IsActivated(podium)) return false;
            _executing = podium;
            started = true;
            return true;
        }

        public void EndPodiumInteract(Interaction_WeaponSelectionPodium podium)
        {
            _executing = null;
            // Vanilla refuses silently, e.g. a second weapon before the partner has one.
            if (!WeaponNative.IsActivated(podium)) return;
            PodiumEntry entry = FindPodium(podium);
            if (entry != null && _book.MarkTaken(entry.Id, ProtocolConstants.HostPlayerId))
            {
                _stateDirty = true;
                _log.Info($"[WEAPON] Host took offer #{entry.Id} ({entry.Path}).");
            }
        }

        public bool BeginPodiumReroll(Interaction_WeaponSelectionPodium podium)
        {
            if (_executing == podium || !Connected) return true;
            if (IsHost) return !WeaponNative.IsActivated(podium);
            // Vanilla already handles "not available" and "too expensive" without changing anything.
            if (!WeaponNative.CanReroll(podium) || !CanAffordReroll(podium)) return true;
            ClaimPodium(podium, WeaponClaimAction.RerollOffer);
            return false;
        }

        /// <summary>Replaces the native walk-up-and-equip routine when the partner is the one picking.</summary>
        public void ReplayPickup(Interaction_WeaponSelectionPodium podium)
        {
            WeaponNative.HideGoop(podium);
            podium.SetWeaponInactive();
            int extraLevels = Mathf.Max(0, podium.LevelIncreaseAmount - 1);
            if (podium.Type == Interaction_WeaponSelectionPodium.Types.Curse)
            {
                DataManager.Instance.CurrentRunCurseLevel += extraLevels;
                DataManager.Instance.AddCurse(podium.TypeOfWeapon);
            }
            else
            {
                DataManager.Instance.CurrentRunWeaponLevel += extraLevels;
            }
        }

        /// <summary>Vanilla only counts players who exist, so a slow-loading partner would find the first room already open.</summary>
        public bool ConfirmEveryoneArmed()
        {
            if (!Connected || PlayerFarming.players.Count > 1) return true;
            _doorsHeldForPartner = true;
            return false;
        }

        public void OnDropCreated(Interaction_WeaponPickUp pickup)
        {
            if (_spawningDrop) return;
            Purge();
            DropEntry entry = new DropEntry { Pickup = pickup, Room = pickup.GetComponentInParent<GenerateRoom>() };
            _drops.Add(entry);
            if (!HostRollsOffers)
            {
                HostRegisterDrop(entry);
                return;
            }
            if (!Connected || !TryGetScope(out WeaponRoomScope scope)) return;
            entry.ClientToken = _nextClientToken++;
            _send(WeaponPackets.BuildDropCreated(scope, WeaponNative.ReadDrop(pickup, 0, entry.ClientToken)), DeliveryMode.ReliableOrdered);
        }

        /// <summary>Runs before picking up or recycling a dropped weapon. False stops the native call.</summary>
        public bool BeginDropInteract(Interaction_WeaponPickUp pickup, bool recycle)
        {
            if (_executing == pickup || !Connected) return true;
            DropEntry entry = FindDrop(pickup);
            if (entry == null) return true;
            if (entry.Consumed) return false;
            if (IsHost)
            {
                ConsumeDrop(entry);
                return true;
            }
            // Without an id the host has not confirmed this drop yet.
            if (entry.Id != 0)
            {
                SendClaim(entry.Id, recycle ? WeaponClaimAction.RecycleDrop : WeaponClaimAction.TakeDrop,
                    (int)pickup.TypeOfWeapon, pickup.WeaponLevel);
            }
            return false;
        }

        // ---------------- HOST ----------------

        private void HostTick(WeaponRoomScope scope)
        {
            ObservePodiums();
            // Vanilla raises the curse level only once its pick-up animation is over.
            if (!_lastHostScope.HasValue || !_lastHostScope.Value.Equals(scope)
                || _sentWeaponLevel != DataManager.Instance.CurrentRunWeaponLevel
                || _sentCurseLevel != DataManager.Instance.CurrentRunCurseLevel)
            {
                _lastHostScope = scope;
                _stateDirty = true;
            }
            if (!_stateDirty) return;
            _stateDirty = false;
            _sentWeaponLevel = DataManager.Instance.CurrentRunWeaponLevel;
            _sentCurseLevel = DataManager.Instance.CurrentRunCurseLevel;
            SendState(scope);
        }

        private void ObservePodiums()
        {
            for (int i = 0; i < _podiums.Count; i++)
            {
                PodiumEntry entry = _podiums[i];
                if (entry.Podium == null || !InCurrentRoom(entry.Podium, entry.Room) || !WeaponNative.HasOffer(entry.Podium)) continue;
                if (entry.Id == 0) entry.Id = _nextId++;
                if (!_book.Observe(WeaponNative.ReadOffer(entry.Podium, entry.Id, entry.Path, entry.Position))) continue;
                _stateDirty = true;
                _book.TryGetOffer(entry.Id, out WeaponOffer offer);
                _log.Info($"[WEAPON] Offer #{offer.Id} {offer.Kind} item={offer.Item} L{offer.Level} {offer.Status} takenBy={offer.TakenBy} path={offer.Path}");
            }
        }

        private void SendState(WeaponRoomScope scope)
        {
            WeaponRoomState state = new WeaponRoomState
            {
                Scope = scope,
                RunWeaponLevel = DataManager.Instance.CurrentRunWeaponLevel,
                RunCurseLevel = DataManager.Instance.CurrentRunCurseLevel
            };
            for (int i = 0; i < _podiums.Count; i++)
            {
                PodiumEntry entry = _podiums[i];
                if (InCurrentRoom(entry.Podium, entry.Room) && _book.TryGetOffer(entry.Id, out WeaponOffer offer)) state.Offers.Add(offer);
            }
            for (int i = 0; i < _drops.Count; i++)
            {
                DropEntry entry = _drops[i];
                if (!entry.Consumed && entry.Pickup != null && InCurrentRoom(entry.Pickup, entry.Room))
                {
                    state.Drops.Add(WeaponNative.ReadDrop(entry.Pickup, entry.Id, entry.ClientToken));
                }
            }
            _send(state.Serialize(), DeliveryMode.ReliableOrdered);
            _log.Info($"[WEAPON] Sent state {scope}: offers={state.Offers.Count} drops={state.Drops.Count} runLevels={state.RunWeaponLevel}/{state.RunCurseLevel}");
        }

        private void HostHandleClaim(WeaponClaim claim)
        {
            // The host may have used a podium since the last tick; judge the claim on what is true now.
            if (TryGetScope(out WeaponRoomScope scope)) ObservePodiums();
            WeaponClaimResult result = _book.Claim(claim, scope, PartnerId, playerIsLamb: false);
            if (result.Outcome == WeaponClaimOutcome.Granted) CommitClaim(ref result);
            _partnerActiveAt = Time.unscaledTimeAsDouble;
            _stateDirty = true;
            _send(result.Serialize(), DeliveryMode.ReliableOrdered);
            _log.Info($"[WEAPON] Claim #{claim.ClaimId} {claim.Action} target=#{claim.TargetId} item={claim.Item} L{claim.Level} -> {result.Outcome}");
        }

        private void CommitClaim(ref WeaponClaimResult result)
        {
            switch (result.Action)
            {
                case WeaponClaimAction.TakeOffer:
                    PodiumEntry taken = FindPodium(result.TargetId);
                    if (taken == null || !ReplayPartnerPick(taken.Podium))
                    {
                        _book.Release(result.TargetId);
                        result.Outcome = WeaponClaimOutcome.NotAllowed;
                    }
                    break;

                case WeaponClaimAction.RerollOffer:
                    PodiumEntry rerolled = FindPodium(result.TargetId);
                    PlayerFarming partner = _runtime.RemotePlayers.RemotePlayer;
                    if (rerolled == null || partner == null)
                    {
                        result.Outcome = WeaponClaimOutcome.NotAllowed;
                    }
                    else if (!CanAffordReroll(rerolled.Podium))
                    {
                        result.Outcome = WeaponClaimOutcome.CannotAfford;
                    }
                    else
                    {
                        RunNative(rerolled.Podium, () => rerolled.Podium.OnSecondaryInteract(partner.state));
                    }
                    break;

                case WeaponClaimAction.TakeDrop:
                case WeaponClaimAction.RecycleDrop:
                    DropEntry drop = FindDrop(result.TargetId);
                    if (drop != null)
                    {
                        drop.Consumed = true;
                        UnityEngine.Object.Destroy(drop.Pickup.gameObject);
                    }
                    break;
            }
        }

        private void HostHandleDropCreated(WeaponRoomScope scope, WeaponDrop drop)
        {
            if (!TryGetScope(out WeaponRoomScope current) || !current.Equals(scope))
            {
                _log.Warn($"[WEAPON] Ignored drop from {scope}: host is in {current}.");
                return;
            }
            HostRegisterDrop(SpawnDrop(drop));
        }

        private void HostRegisterDrop(DropEntry entry)
        {
            entry.Id = _nextId++;
            _book.AddDrop(WeaponNative.ReadDrop(entry.Pickup, entry.Id, entry.ClientToken));
            _stateDirty = true;
        }

        private void ConsumeDrop(DropEntry entry)
        {
            entry.Consumed = true;
            _book.RemoveDrop(entry.Id);
            _stateDirty = true;
        }

        private void OfferCatchUp(WeaponRunScope run)
        {
            PlayerFarming lamb = Local;
            if (lamb == null || !_partnerScope.HasValue || !_partnerScope.Value.Equals(run)) return;
            // Cheap exit for the normal case.
            if (_partnerLoadout.Weapon != WeaponLoadout.NoEquipment && _partnerLoadout.Curse != WeaponLoadout.NoEquipment) return;

            bool weaponOpen = false;
            bool curseOpen = false;
            for (int i = 0; i < _podiums.Count; i++)
            {
                PodiumEntry entry = _podiums[i];
                if (!InCurrentRoom(entry.Podium, entry.Room) || !_book.TryGetOffer(entry.Id, out WeaponOffer offer)
                    || !offer.IsOpen || offer.LambOnly) continue;
                weaponOpen |= offer.Kind == WeaponOfferKind.Weapon;
                curseOpen |= offer.Kind == WeaponOfferKind.Curse;
            }

            double idle = Time.unscaledTimeAsDouble - _partnerActiveAt;
            WeaponLoadout source = WeaponNative.ReadLoadout(lamb);
            if (_partnerGear is WeaponLoadout own)
            {
                if (own.Weapon != WeaponLoadout.NoEquipment && source.Weapon != WeaponLoadout.NoEquipment)
                {
                    source.Weapon = own.Weapon;
                    source.WeaponLevel = own.WeaponLevel;
                }
                if (own.Curse != WeaponLoadout.NoEquipment && source.Curse != WeaponLoadout.NoEquipment)
                {
                    source.Curse = own.Curse;
                    source.CurseLevel = own.CurseLevel;
                }
            }
            if (!WeaponRules.TryGetCatchUp(source, _partnerLoadout, weaponOpen, curseOpen, idle, out WeaponLoadout gear, _partnerArriving)) return;
            _partnerActiveAt = Time.unscaledTimeAsDouble;
            _send(WeaponPackets.BuildCatchUp(run, gear), DeliveryMode.ReliableOrdered);
            _log.Info($"[WEAPON] Partner is unarmed with nothing left to choose; handing over {(_partnerGear.HasValue ? "what they had" : "the Lamb's gear")}: {gear}");
        }

        // ---------------- CLIENT ----------------

        private void ClientTick(WeaponRoomScope scope)
        {
            if (_state == null || !_state.Scope.Equals(scope))
            {
                if (Time.unscaledTime < _nextRequestAt) return;
                _nextRequestAt = Time.unscaledTime + RequestIntervalSeconds;
                _send(WeaponPackets.BuildStateRequest(scope), DeliveryMode.ReliableOrdered);
                return;
            }

            // The host's levels win over whatever the native pick-up routine adds here.
            DataManager.Instance.CurrentRunWeaponLevel = _state.RunWeaponLevel;
            DataManager.Instance.CurrentRunCurseLevel = _state.RunCurseLevel;

            if (Time.unscaledTime < _nextBindAt) return;
            // Podiums can appear after their offer, e.g. the second one slides out once the Goat has spawned.
            int unbound = ApplyOffers();
            _nextBindAt = unbound > 0 ? Time.unscaledTime + BindRetrySeconds : float.PositiveInfinity;
            if (unbound != _unboundOffers)
            {
                _unboundOffers = unbound;
                _log.Info($"[WEAPON] State {scope}: offers={_state.Offers.Count} unbound={unbound} drops={_state.Drops.Count}");
            }
            ApplyDrops();
        }

        private int ApplyOffers()
        {
            int unbound = 0;
            for (int i = 0; i < _state.Offers.Count; i++)
            {
                WeaponOffer offer = _state.Offers[i];
                PodiumEntry entry = FindPodium(offer.Id) ?? BindPodium(offer);
                if (entry == null)
                {
                    unbound++;
                    continue;
                }
                ApplyOffer(entry, offer);
            }
            return unbound;
        }

        private PodiumEntry BindPodium(in WeaponOffer offer)
        {
            _candidates.Clear();
            for (int i = 0; i < _podiums.Count; i++)
            {
                PodiumEntry entry = _podiums[i];
                bool free = entry.Id == 0 && (entry.Room == null || entry.Room.gameObject == BiomeGenerator.Instance.CurrentRoom.GameObject);
                _candidates.Add(new WeaponOffer { Path = free ? entry.Path : null, X = entry.Position.x, Y = entry.Position.y });
            }
            int match = WeaponRules.MatchOffer(offer, _candidates);
            return match < 0 ? null : _podiums[match];
        }

        private void ApplyOffer(PodiumEntry entry, WeaponOffer offer)
        {
            bool known = entry.Id != 0;
            WeaponOffer previous = entry.Offer;
            if (known && previous.SameContent(offer)) return;
            entry.Id = offer.Id;
            entry.Offer = offer;

            // Our own pick is already playing here; the podium must not be redrawn under it.
            if (WeaponNative.IsActivated(entry.Podium)) return;

            if (!known || previous.Item != offer.Item || previous.Level != offer.Level || previous.Kind != offer.Kind || offer.IsOpen)
            {
                WeaponNative.ShowOffer(entry.Podium, offer);
                // Untaken but busy is only ever a reroll.
                if (known && previous.Status == WeaponOfferStatus.Busy && offer.IsOpen) WeaponNative.ShowReroll(entry.Podium);
            }

            if (offer.TakenBy == PartnerId && known && previous.IsOpen)
            {
                // Seen live: replay it natively so room scripts listening to the podium run here too.
                if (!ReplayPartnerPick(entry.Podium)) WeaponNative.ShowSpent(entry.Podium);
            }
            else if (offer.TakenBy != WeaponOffer.NotTaken || offer.Status == WeaponOfferStatus.Spent)
            {
                WeaponNative.ShowSpent(entry.Podium);
            }
        }

        private void ApplyDrops()
        {
            for (int i = 0; i < _state.Drops.Count; i++)
            {
                WeaponDrop drop = _state.Drops[i];
                if (FindDrop(drop.Id) != null) continue;
                DropEntry own = drop.ClientToken != 0 ? FindDropByToken(drop.ClientToken) : null;
                if (own != null) own.Id = drop.Id;
                else SpawnDrop(drop).Id = drop.Id;
            }

            for (int i = 0; i < _drops.Count; i++)
            {
                DropEntry entry = _drops[i];
                if (entry.Id == 0 || entry.Consumed || entry.Pickup == null || !InCurrentRoom(entry.Pickup, entry.Room)) continue;
                bool listed = false;
                for (int j = 0; j < _state.Drops.Count && !listed; j++) listed = _state.Drops[j].Id == entry.Id;
                if (listed) continue;
                entry.Consumed = true;
                UnityEngine.Object.Destroy(entry.Pickup.gameObject);
            }
        }

        private void ClaimPodium(Interaction_WeaponSelectionPodium podium, WeaponClaimAction action)
        {
            PodiumEntry entry = FindPodium(podium);
            if (entry == null || entry.Id == 0 || !entry.Offer.IsOpen) return;
            SendClaim(entry.Id, action, entry.Offer.Item, entry.Offer.Level);
        }

        private void SendClaim(int targetId, WeaponClaimAction action, int item, int level)
        {
            if (_pendingClaimId != 0 || !TryGetScope(out WeaponRoomScope scope)) return;
            WeaponClaim claim = new WeaponClaim
            {
                ClaimId = _nextClaimId++,
                Scope = scope,
                TargetId = targetId,
                Action = action,
                Item = item,
                Level = level
            };
            _pendingClaimId = claim.ClaimId;
            _claimExpiresAt = Time.unscaledTime + ClaimTimeoutSeconds;
            _send(claim.Serialize(), DeliveryMode.ReliableOrdered);
            _log.Info($"[WEAPON] Claiming {action} target=#{targetId} item={item} L{level} (claim #{claim.ClaimId}).");
        }

        private void ClientHandleResult(WeaponClaimResult result)
        {
            if (result.ClaimId == _pendingClaimId) _pendingClaimId = 0;
            _log.Info($"[WEAPON] Claim #{result.ClaimId} {result.Action} target=#{result.TargetId} -> {result.Outcome}");
            if (result.Outcome != WeaponClaimOutcome.Granted)
            {
                if (result.Outcome == WeaponClaimOutcome.AlreadyTaken) _runtime.ShowToast("Your partner already took that.");
                return;
            }

            PlayerFarming local = Local;
            if (local == null)
            {
                _log.Warn("[WEAPON] Granted item arrived without a local player.");
                return;
            }

            bool done;
            switch (result.Action)
            {
                case WeaponClaimAction.TakeOffer:
                    PodiumEntry entry = FindPodium(result.TargetId);
                    if (entry != null)
                    {
                        RunNative(entry.Podium, () => entry.Podium.OnInteract(local.state));
                        done = WeaponNative.IsActivated(entry.Podium);
                    }
                    else done = false;
                    break;
                case WeaponClaimAction.TakeDrop:
                case WeaponClaimAction.RecycleDrop:
                    DropEntry drop = FindDrop(result.TargetId);
                    done = drop != null;
                    if (done)
                    {
                        drop.Consumed = true;
                        RunNative(drop.Pickup, () =>
                        {
                            if (result.Action == WeaponClaimAction.TakeDrop) drop.Pickup.OnInteract(local.state);
                            else drop.Pickup.OnSecondaryInteract(local.state);
                        });
                    }
                    else if (result.Action == WeaponClaimAction.RecycleDrop) return;
                    break;
                default:
                    // The host performed the reroll; the new offer arrives with the next state.
                    return;
            }

            if (done) return;
            // The host has already given this item away to us, so never lose it to a local refusal.
            _log.Warn($"[WEAPON] Native pick-up of #{result.TargetId} did not start; equipping directly.");
            WeaponNative.Equip(local, result.Kind, result.Item, result.Level);
        }

        private void ClientHandleCatchUp(WeaponRunScope scope, WeaponLoadout gear)
        {
            PlayerFarming local = Local;
            if (local == null || !TryGetScope(out WeaponRoomScope current) || !current.Run.Equals(scope)) return;
            if (gear.Weapon != WeaponLoadout.NoEquipment && local.currentWeapon == EquipmentType.None)
            {
                WeaponNative.Equip(local, WeaponOfferKind.Weapon, gear.Weapon, gear.WeaponLevel);
            }
            if (gear.Curse != WeaponLoadout.NoEquipment && local.currentCurse == EquipmentType.None)
            {
                WeaponNative.Equip(local, WeaponOfferKind.Curse, gear.Curse, gear.CurseLevel);
            }
            _log.Info($"[WEAPON] Joined after the opening choice; received {gear}");
        }

        // ---------------- LOADOUTS ----------------

        private void SendLoadoutIfChanged(WeaponRunScope run)
        {
            PlayerFarming local = Local;
            if (!WeaponNative.IsReady(local)) return;
            WeaponLoadout loadout = WeaponNative.ReadLoadout(local);
            bool newScope = !_sentScope.HasValue || !_sentScope.Value.Equals(run);
            if (!newScope && _sentLoadout.Equals(loadout)) return;
            SendLoadout(run, loadout, wantsReply: newScope);
        }

        private void SendLoadout(WeaponRunScope run, WeaponLoadout loadout, bool wantsReply)
        {
            _sentScope = run;
            _sentLoadout = loadout;
            _send(WeaponPackets.BuildLoadout(run, loadout, wantsReply), DeliveryMode.ReliableOrdered);
            _log.Info($"[WEAPON] Local loadout {loadout} in {run}");
        }

        private void HandleLoadout(WeaponRunScope scope, WeaponLoadout loadout, bool wantsReply)
        {
            _partnerScope = scope;
            _partnerLoadout = loadout;
            _partnerActiveAt = Time.unscaledTimeAsDouble;
            if (loadout.Weapon != WeaponLoadout.NoEquipment)
            {
                _partnerArriving = false;
                if (IsHost) _partnerGear = loadout;
            }
            _log.Info($"[WEAPON] Partner loadout {loadout} in {scope}");

            if (!TryGetScope(out WeaponRoomScope current) || !current.Run.Equals(scope)) return;
            // A partner who just arrived missed whatever we sent before their scene loaded.
            PlayerFarming local = Local;
            if (wantsReply && WeaponNative.IsReady(local)) SendLoadout(current.Run, WeaponNative.ReadLoadout(local), wantsReply: false);
            ShowPartnerLoadout(current.Run);
        }

        private void ShowPartnerLoadout(WeaponRunScope run)
        {
            // Scoped to the floor, so last run's weapon can never arm the avatar and unlock the opening room.
            if (!_partnerScope.HasValue || !_partnerScope.Value.Equals(run)) return;
            PlayerFarming avatar = _runtime.RemotePlayers.RemotePlayer;
            if (WeaponNative.IsReady(avatar)) WeaponNative.ShowLoadout(avatar, Local, _partnerLoadout);
        }

        // ---------------- HELPERS ----------------

        private bool ReplayPartnerPick(Interaction_WeaponSelectionPodium podium)
        {
            PlayerFarming partner = _runtime.RemotePlayers.RemotePlayer;
            if (partner == null || partner.state == null) return false;
            IsReplayingPartner = true;
            try
            {
                RunNative(podium, () => podium.OnInteract(partner.state));
            }
            finally
            {
                IsReplayingPartner = false;
            }
            if (!WeaponNative.IsActivated(podium)) return false;
            // Weapons and curses unlock the room through the partner's loadout; an Instant relic never shows up in one.
            if (podium.Type == Interaction_WeaponSelectionPodium.Types.Relic) WeaponNative.TryToOpenDoors(podium);
            return true;
        }

        private void RunNative(Interaction target, Action action)
        {
            _executing = target;
            try
            {
                action();
            }
            finally
            {
                _executing = null;
            }
        }

        private DropEntry SpawnDrop(in WeaponDrop drop)
        {
            _spawningDrop = true;
            try
            {
                GenerateRoom room = BiomeGenerator.Instance.CurrentRoom.generateRoom;
                DropEntry entry = new DropEntry
                {
                    Pickup = WeaponNative.SpawnDrop(drop, room.transform),
                    Room = room,
                    ClientToken = drop.ClientToken
                };
                _drops.Add(entry);
                return entry;
            }
            finally
            {
                _spawningDrop = false;
            }
        }

        private static bool CanAffordReroll(Interaction_WeaponSelectionPodium podium) =>
            Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.BLACK_GOLD) >= WeaponNative.RerollCost(podium);

        private PodiumEntry FindPodium(Interaction_WeaponSelectionPodium podium)
        {
            for (int i = 0; i < _podiums.Count; i++) if (ReferenceEquals(_podiums[i].Podium, podium)) return _podiums[i];
            return null;
        }

        private PodiumEntry FindPodium(int id)
        {
            for (int i = 0; i < _podiums.Count; i++) if (_podiums[i].Id == id && _podiums[i].Podium != null) return _podiums[i];
            return null;
        }

        private DropEntry FindDrop(Interaction_WeaponPickUp pickup)
        {
            for (int i = 0; i < _drops.Count; i++) if (ReferenceEquals(_drops[i].Pickup, pickup)) return _drops[i];
            return null;
        }

        private DropEntry FindDrop(int id)
        {
            for (int i = 0; i < _drops.Count; i++) if (_drops[i].Id == id && _drops[i].Pickup != null) return _drops[i];
            return null;
        }

        private DropEntry FindDropByToken(int token)
        {
            for (int i = 0; i < _drops.Count; i++) if (_drops[i].ClientToken == token && _drops[i].Pickup != null) return _drops[i];
            return null;
        }

        private void LogSummary(WeaponRoomScope scope)
        {
            if (Time.unscaledTime < _nextSummaryAt) return;
            _nextSummaryAt = Time.unscaledTime + 2f;
            PlayerFarming local = Local;
            PlayerFarming avatar = _runtime.RemotePlayers.RemotePlayer;
            string summary = $"[WEAPON] {(IsHost ? "Host" : "Client")} scope={scope} podiums={_podiums.Count} unbound={_unboundOffers} drops={_drops.Count}"
                + $" local={(WeaponNative.IsReady(local) ? WeaponNative.ReadLoadout(local).ToString() : "none")}"
                + $" partner={(_partnerScope.HasValue ? _partnerLoadout + "@" + _partnerScope.Value : "unknown")}"
                + $" avatar={(WeaponNative.IsReady(avatar) ? WeaponNative.ReadLoadout(avatar).ToString() : "none")}"
                + $" runLevels={DataManager.Instance.CurrentRunWeaponLevel}/{DataManager.Instance.CurrentRunCurseLevel} doorsOpen={RoomLockController.DoorsOpen}";
            if (summary == _lastSummary) return;
            _lastSummary = summary;
            _log.Info(summary);
        }
    }
}
