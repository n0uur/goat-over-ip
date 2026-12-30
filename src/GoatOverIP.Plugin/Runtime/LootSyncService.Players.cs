using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // What each player owns for the length of a run: tarot cards and relics.
    public sealed partial class LootSyncService
    {
        /// <summary>Vanilla swaps both players' gear this long after the relic was used.</summary>
        private const float SwapDelaySeconds = 0.5f;

        private sealed class RelicFrame
        {
            public RelicType Relic;
            public int Seed;
            public int Weapon;
            public int Curse;
            public bool Consumed;
            public UnityEngine.Random.State Before;
        }

        private readonly RelicGate _relicGate = new RelicGate();
        private readonly List<RelicFrame> _relics = new List<RelicFrame>();
        private readonly System.Random _seeds = new System.Random();
        private readonly List<LootCard> _held = new List<LootCard>();
        private readonly List<LootCard> _found = new List<LootCard>();
        private readonly List<LootCard> _sentHeld = new List<LootCard>();
        private readonly List<LootCard> _sentFound = new List<LootCard>();
        private readonly List<LootCard> _shown = new List<LootCard>();
        private readonly List<LootCard> _removed = new List<LootCard>();
        private readonly List<LootCard> _added = new List<LootCard>();
        private List<LootCard> _partnerHeld;
        private List<LootCard> _partnerFound;
        private PlayerFarming _shownAvatar;
        private bool _sentTrinkets;
        private int _relicSequence;
        private RelicType _lastRelic;
        private int _relicLootDepth;
        private InventoryItem.ITEM_TYPE _spawning;
        private RelicUse? _pendingSwap;
        private float _swapAt;

        /// <summary>True while the partner's relic runs on their avatar. Its hits are real on the host and only shown on the client.</summary>
        public bool IsRunningRemoteRelic { get; private set; }

        private void TickPlayers()
        {
            SendTrinkets();
            ShowTrinkets();
            if (_pendingSwap.HasValue && Time.unscaledTime >= _swapAt) FinishSwap();
        }

        // ---------------- TAROT ----------------

        // Each game owns the hand of its own player; native draws, table choices and run resets already happened on it.
        private void SendTrinkets()
        {
            PlayerFarming local = Local;
            if (local == null) return;
            LootNative.ReadCards(local.RunTrinkets, _held);
            LootNative.ReadCards(local.FoundTrinkets, _found);
            if (_sentTrinkets && Same(_held, _sentHeld) && Same(_found, _sentFound)) return;
            _sentTrinkets = true;
            Copy(_held, _sentHeld);
            Copy(_found, _sentFound);
            _send(LootPackets.BuildTrinkets(_held, _found), DeliveryMode.ReliableOrdered);
        }

        private void HandleTrinkets(List<LootCard> held, List<LootCard> found)
        {
            _partnerHeld = held;
            _partnerFound = found;
        }

        private void ShowTrinkets()
        {
            PlayerFarming avatar = Avatar;
            if (_partnerHeld == null || !WeaponNative.IsReady(avatar)) return;
            // The game clears both hands between runs; compare with what is there instead of what we last wrote.
            LootNative.ReadCards(avatar.RunTrinkets, _shown);
            if (avatar == _shownAvatar && Same(_shown, _partnerHeld) && _partnerFound == null) return;
            bool seenLive = avatar == _shownAvatar;
            _shownAvatar = avatar;

            LootRules.DiffCards(_shown, _partnerHeld, _removed, _added);
            for (int i = 0; i < _removed.Count; i++) TrinketManager.RemoveTrinket((TarotCards.Card)_removed[i].Card, avatar);
            for (int i = 0; i < _added.Count; i++) LootNative.ShowCard(avatar, _added[i], seenLive);
            if (_partnerFound == null) return;
            avatar.FoundTrinkets.Clear();
            for (int i = 0; i < _partnerFound.Count; i++)
            {
                avatar.FoundTrinkets.Add(new TarotCards.TarotCard((TarotCards.Card)_partnerFound[i].Card, _partnerFound[i].Upgrade));
            }
            _partnerFound = null;
        }

        /// <summary>A native reward for the partner, e.g. the second card of the tarot table. Their own game adds it.</summary>
        public bool BeforeAddTrinket(TarotCards.TarotCard card, PlayerFarming player)
        {
            if (!Connected || card == null || player == null || !_runtime.RemotePlayers.IsRemotePlayer(player)) return true;
            _send(LootPackets.BuildTrinketGift(new LootCard((int)card.CardType, card.UpgradeIndex)), DeliveryMode.ReliableOrdered);
            return false;
        }

        private void HandleTrinketGift(LootCard card)
        {
            PlayerFarming local = Local;
            if (local == null || !Enum.IsDefined(typeof(TarotCards.Card), card.Card))
            {
                _log.Warn($"[LOOT] Tarot card {card.Card} from the partner was lost.");
                return;
            }
            TrinketManager.AddTrinket(new TarotCards.TarotCard((TarotCards.Card)card.Card, card.Upgrade), local);
        }

        /// <summary>Vanilla emptied every hand for a new run; the partner's next message fills theirs again.</summary>
        public void OnRunReset() => _partnerHeld = null;

        /// <summary>The fleece that comes with three ghosts brings them for the partner too: their hits count on the host.</summary>
        public void ShowFleeceGhosts(PlayerFarming avatar)
        {
            if (DataManager.Instance.PlayerFleece != 678) return;
            TarotCards.TarotCard ghost = new TarotCards.TarotCard(TarotCards.Card.SummonGhost, 0);
            for (int i = 0; i < 3; i++) TarotCards.ApplyInstantEffects(ghost, avatar);
        }

        private static bool Same(List<LootCard> a, List<LootCard> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!a[i].Equals(b[i])) return false;
            return true;
        }

        private static void Copy(List<LootCard> from, List<LootCard> to)
        {
            to.Clear();
            to.AddRange(from);
        }

        // ---------------- RELICS ----------------

        /// <summary>Runs before PlayerRelic.UseRelic. False stops it; started tells whether EndRelic must follow.</summary>
        public bool BeginRelic(PlayerRelic holder, RelicType relic, out bool started)
        {
            started = false;
            if (IsRunningRemoteRelic) return true;
            PlayerFarming user = holder.GetComponent<PlayerFarming>();
            if (_runtime.RemotePlayers.IsRemotePlayer(user)) return false;
            if (!Connected) return true;

            RelicFrame frame = new RelicFrame
            {
                Relic = relic,
                Seed = _seeds.Next(),
                Weapon = (int)user.currentWeapon,
                Curse = (int)user.currentCurse,
                Before = UnityEngine.Random.state
            };
            _relics.Add(frame);
            // A random relic only picks another one, whose own call is the one to share.
            if (!LootNative.IsWrapper(relic))
            {
                _lastRelic = relic;
                UnityEngine.Random.InitState(frame.Seed);
            }
            started = true;
            return true;
        }

        /// <summary>The native call got as far as spending the relic instead of refusing.</summary>
        public void OnRelicConsumed(RelicType relic)
        {
            if (_relics.Count > 0 && _relics[_relics.Count - 1].Relic == relic) _relics[_relics.Count - 1].Consumed = true;
        }

        public void EndRelic()
        {
            if (_relics.Count == 0) return;
            RelicFrame frame = _relics[_relics.Count - 1];
            _relics.RemoveAt(_relics.Count - 1);
            if (LootNative.IsWrapper(frame.Relic)) return;
            UnityEngine.Random.state = frame.Before;
            if (!frame.Consumed || !Connected || !TryGetScope(out WeaponRoomScope scope)) return;
            _send(new RelicUse
            {
                Sequence = ++_relicSequence,
                Scope = scope,
                Relic = (int)frame.Relic,
                Seed = frame.Seed,
                Weapon = frame.Weapon,
                Curse = frame.Curse
            }.Serialize(), DeliveryMode.ReliableOrdered);
        }

        private void HandleRelicUsed(RelicUse use)
        {
            PlayerFarming avatar = Avatar;
            RelicData relic = EquipmentManager.GetRelicData((RelicType)use.Relic);
            if (relic == null || !TryGetScope(out WeaponRoomScope scope)) return;
            if (Host)
            {
                RelicType carried = (RelicType)_runtime.WeaponSync.PartnerRelic;
                bool any = LootNative.IsWrapper(carried) || relic.InteractionType == RelicInteractionType.Instant;
                if (!_relicGate.Accept(use, scope, (int)carried, any, avatar != null && avatar.IsKnockedOut))
                {
                    _log.Warn($"[LOOT] Refused relic {relic.RelicType}: the partner carries {carried}.");
                    return;
                }
            }
            else if (!use.Scope.Equals(scope))
            {
                return;
            }

            if (relic.RelicType == RelicType.LoadoutSwap_Coop)
            {
                _pendingSwap = use;
                _swapAt = Time.unscaledTime + SwapDelaySeconds;
            }
            if (!WeaponNative.IsReady(avatar)) return;
            if (LootNative.IsPersonal(relic.RelicType))
            {
                LootNative.ShowRelicEffect(avatar, relic);
                return;
            }

            UnityEngine.Random.State before = UnityEngine.Random.state;
            UnityEngine.Random.InitState(use.Seed);
            IsRunningRemoteRelic = true;
            try
            {
                // Afterwards the partner's loadout puts back whatever they still carry.
                avatar.playerRelic.CurrentRelic = relic;
                avatar.currentRelicType = relic.RelicType;
                avatar.playerRelic.UseRelic(relic.RelicType);
            }
            catch (Exception ex)
            {
                _log.Error($"[LOOT] Relic {relic.RelicType} failed on the partner's avatar: {ex}");
            }
            finally
            {
                IsRunningRemoteRelic = false;
                UnityEngine.Random.state = before;
            }
        }

        // Our half of the swap: take what the partner held when they used it, at our own level, as vanilla does.
        private void FinishSwap()
        {
            RelicUse use = _pendingSwap.Value;
            _pendingSwap = null;
            PlayerFarming local = Local;
            if (!WeaponNative.IsReady(local)) return;
            if (DataManager.Instance.PlayerFleece != 6 && use.Weapon != WeaponLoadout.NoEquipment)
            {
                local.playerWeapon.SetWeapon((EquipmentType)use.Weapon, local.currentWeaponLevel);
                local.TimedAction(1.6f, null, local.CurrentWeaponInfo.WeaponData.PickupAnimationKey);
            }
            if (use.Curse != WeaponLoadout.NoEquipment) local.playerSpells.SetSpell((EquipmentType)use.Curse, local.currentCurseLevel);
        }

        /// <summary>
        /// The enemy gamble lands seconds after the relic was used, on dice only its user's game rolled.
        /// A hostile result has to be the host's; an ally fights in both games.
        /// </summary>
        public bool BeforeRelicEnemy(PlayerRelic holder, bool friendly)
        {
            if (!Connected || _lastRelic != RelicType.EnemyFiftyFifty_Corrupted || !TryGetScope(out WeaponRoomScope scope) || !PartnerHere
                || _runtime.RemotePlayers.IsRemotePlayer(holder.GetComponent<PlayerFarming>())) return true;
            if (!friendly && Host) return true;
            _send(LootPackets.BuildRelicEnemy(scope, friendly), DeliveryMode.ReliableOrdered);
            return friendly;
        }

        private void HandleRelicEnemy(WeaponRoomScope scope, bool friendly)
        {
            if (!friendly && !Host || !IsHere(scope) || !WeaponNative.IsReady(Avatar)) return;
            LootNative.SpawnGambledEnemy(Avatar, friendly);
        }

        /// <summary>Only the host may remove an enemy from the fight.</summary>
        public bool MayTurnEnemyIntoCritter => Host || !Connected || !PartnerHere;

        /// <summary>A follower dies for the relic once, by the host's hand; the user's health is restored where they play.</summary>
        public bool HostKillsRelicFollower => Connected && !Host;

        // Bones and hearts a relic shakes out of the room are rolled in both games; everything else it drops is its user's.
        public void BeginRelicLoot() => _relicLootDepth++;

        public void EndRelicLoot()
        {
            if (_relicLootDepth > 0) _relicLootDepth--;
        }

        public void BeginItemSpawn(InventoryItem.ITEM_TYPE type) => _spawning = type;

        public void EndItemSpawn() => _spawning = InventoryItem.ITEM_TYPE.NONE;

        private bool SpawnsRelicLoot(PickUp body) =>
            _relicLootDepth > 0 && body != null && !Host && PartnerHere
            && (_spawning == InventoryItem.ITEM_TYPE.BONE || _spawning == InventoryItem.ITEM_TYPE.BLUE_HEART || _spawning == InventoryItem.ITEM_TYPE.BLACK_HEART);

        // ---------------- LIFECYCLE ----------------

        private void LeavePlayers()
        {
            _relics.Clear();
            _relicLootDepth = 0;
            _spawning = InventoryItem.ITEM_TYPE.NONE;
            _pendingSwap = null;
            _sentTrinkets = false;
        }

        private void ResetPlayers()
        {
            LeavePlayers();
            _relicGate.Reset();
            _relicSequence = 0;
            _partnerHeld = null;
            _partnerFound = null;
            _shownAvatar = null;
        }
    }
}
