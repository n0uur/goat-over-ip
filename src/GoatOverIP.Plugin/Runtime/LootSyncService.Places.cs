using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using MMBiomeGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Chests, reward choices, statues and shops: objects both games built from the same room.
    public sealed partial class LootSyncService
    {
        private const float PlaceTickSeconds = 0.1f;
        private const float RetrySeconds = 0.5f;
        private const float RetryForSeconds = 10f;
        private const float ChestPatienceSeconds = 3f;

        /// <summary>Random state to put back once a native roll that both games share is over.</summary>
        public struct Roll
        {
            internal bool Active;
            internal UnityEngine.Random.State Before;
        }

        private sealed class ChestEntry
        {
            public Interaction_Chest Chest;
            public WeaponRoomScope Scope;
            public LootPlace Place;
            public bool Sent;
        }

        // Client: a chest whose native reveal is running with the host's result still to be written into it.
        private struct ChestResult
        {
            public Interaction_Chest Chest;
            public int Reward;
            public bool HadRelic;
        }

        private struct ChestOrder
        {
            public Interaction_Chest Chest;
            public ChestOpening Opening;
            public float Deadline;
        }

        private sealed class ShopEntry
        {
            public shopKeeperManager Shop;
            public WeaponRoomScope Scope;
            public LootPlace Place;
            public ShopSlotState[] Known;
        }

        private sealed class GambleEntry
        {
            public Interaction Item;
            public WeaponRoomScope Scope;
            public LootPlace Place;
            public GambleState Known;
        }

        private struct Retry
        {
            public Func<bool> Attempt;
            public float Deadline;
        }

        private readonly PlaceLedger _places = new PlaceLedger();
        private readonly ShopLedger _sales = new ShopLedger();
        private readonly List<ChestEntry> _chests = new List<ChestEntry>();
        private readonly List<ChestResult> _chestResults = new List<ChestResult>();
        private readonly List<ChestOrder> _chestOrders = new List<ChestOrder>();
        private readonly HashSet<Interaction_Chest> _waitingChests = new HashSet<Interaction_Chest>();
        private readonly List<ShopEntry> _shops = new List<ShopEntry>();
        private readonly List<GambleEntry> _gambles = new List<GambleEntry>();
        private readonly List<Retry> _retries = new List<Retry>();
        private readonly List<LootPlace> _candidates = new List<LootPlace>();
        private Interaction_Chest _allowedChest;
        private int _nextClaimId = 1;
        private int _placeClaimId;
        private Interaction _claimed;
        private float _placeClaimExpiresAt;
        private float _nextPlaceTickAt;
        private float _nextRetryAt;
        private bool _hadFocus;

        // ---------------- SHARED DICE (LootPatches) ----------------

        /// <summary>Until EndRoll, UnityEngine.Random gives both games the same numbers for this object.</summary>
        public Roll BeginRoll(Component owner, string purpose)
        {
            // Also while hosting alone: whoever joins later has to find what the host already sees.
            if (!_runtime.Session.IsActive) return default;
            Roll roll = new Roll { Active = true, Before = UnityEngine.Random.state };
            TryGetScope(out WeaponRoomScope scope);
            UnityEngine.Random.InitState(LootRules.Seed(PlayerFarming.Location.ToString(), scope.Run.Seed, TimeManager.CurrentDay,
                scope.RoomX, scope.RoomY, LootNative.UniquePath(owner), purpose));
            return roll;
        }

        public void EndRoll(Roll roll)
        {
            if (roll.Active) UnityEngine.Random.state = roll.Before;
        }

        // ---------------- INTERACTIONS (LootPatches) ----------------

        /// <summary>Runs before the native OnInteract of everything in LootNative.OneShots and Gambles. False stops it.</summary>
        public bool BeforeInteract(Interaction item, StateMachine state)
        {
            if (!Connected || _executing == item || state == null) return true;
            PlayerFarming actor = state.GetComponent<PlayerFarming>();
            if (actor == null) return true;
            // The partner's own game runs it for them; stones that collect themselves would run it here too.
            if (_runtime.RemotePlayers.IsRemotePlayer(actor)) return false;

            if (Array.IndexOf(LootNative.Gambles, item.GetType()) >= 0)
            {
                Watch(item);
                return true;
            }
            if (item is Interaction_BuyItem goods) return BeforePurchase(goods);
            if (!LootNative.OneShots.TryGetValue(item.GetType(), out LootNative.OneShot rule) || !rule.WillConsume(item, actor)) return true;

            if (_byObject.TryGetValue(item.gameObject, out Entry entry) && Ensure(entry))
            {
                return entry.Consumed ? !entry.Departing : !entry.Phantom && TryTake(entry, byInteraction: true);
            }
            if (!TryGetScope(out WeaponRoomScope scope)) return true;
            LootPlace place = LootNative.Describe(item);
            if (!Host)
            {
                ClaimPlace(item, new LootPlaceClaim
                {
                    Scope = scope,
                    Place = place,
                    Slot = -1,
                    CostType = (int)InventoryItem.ITEM_TYPE.BLACK_GOLD,
                    Cost = LootNative.Price(item)
                });
                return false;
            }
            if (_places.Take(scope, place, LocalId, Time.unscaledTimeAsDouble) != LootOutcome.Granted) return false;
            _send(LootPackets.BuildPlaceTaken(scope, place), DeliveryMode.ReliableOrdered);
            return true;
        }

        private void ClaimPlace(Interaction item, LootPlaceClaim claim)
        {
            if (_placeClaimId != 0 && Time.unscaledTime < _placeClaimExpiresAt) return;
            claim.ClaimId = _nextClaimId++;
            _placeClaimId = claim.ClaimId;
            _claimed = item;
            _placeClaimExpiresAt = Time.unscaledTime + LootRules.ClaimTimeoutSeconds;
            _send(claim.Serialize(), DeliveryMode.ReliableOrdered);
        }

        private void HostHandlePlaceClaim(LootPlaceClaim claim)
        {
            LootOutcome outcome = claim.Slot >= 0 ? JudgePurchase(claim) : JudgePlace(claim);
            _send(LootPackets.BuildResult(LootMessage.PlaceResult, claim.ClaimId, outcome), DeliveryMode.ReliableOrdered);
            _log.Info($"[LOOT] Partner asks for {claim.Place} slot={claim.Slot}: {outcome}");
        }

        private LootOutcome JudgePlace(LootPlaceClaim claim)
        {
            Type type = OneShotType(claim.Place.Type);
            if (type == null) return LootOutcome.Unknown;
            bool here = IsHere(claim.Scope);
            Interaction item = here ? (Interaction)Resolve(type, claim.Place) : null;
            // Choosing one reward hides its neighbours, so a choice that is not here anymore was lost to the host's.
            if (here && item == null && type == typeof(Interaction_PickUpLoot)) return LootOutcome.AlreadyTaken;
            int cost = item != null ? LootNative.Price(item) : claim.Cost;
            if (cost > 0 && Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.BLACK_GOLD) < cost) return LootOutcome.CannotAfford;

            LootPlace place = item != null ? LootNative.Describe(item) : claim.Place;
            LootOutcome outcome = _places.Take(claim.Scope, place, PartnerId, Time.unscaledTimeAsDouble);
            if (outcome == LootOutcome.Granted && item != null) RunNative(item, () => LootNative.OneShots[type].Retire(item));
            return outcome;
        }

        private void ClientHandlePlaceResult(int claimId, LootOutcome outcome)
        {
            if (claimId != _placeClaimId) return;
            _placeClaimId = 0;
            Interaction item = _claimed;
            _claimed = null;
            PlayerFarming local = Local;
            if (outcome != LootOutcome.Granted)
            {
                if (outcome == LootOutcome.AlreadyTaken) _runtime.ShowToast("Your partner already took that.");
                else if (outcome == LootOutcome.CannotAfford) _runtime.ShowToast("Your partner just spent that money.");
                return;
            }
            if (item == null || local == null || !item.gameObject.activeInHierarchy)
            {
                _log.Warn("[LOOT] A granted reward disappeared before it could be used.");
                return;
            }
            RunNative(item, () => item.OnInteract(local.state));
            // Vanilla refused after all; put it back on the shelf for both.
            if (item is Interaction_BuyItem goods && !goods.Activated) SendSlot(goods);
        }

        private void HandlePlaceTaken(WeaponRoomScope scope, LootPlace place)
        {
            Type type = OneShotType(place.Type);
            if (type == null) return;
            Try(() =>
            {
                Interaction item = IsHere(scope) ? (Interaction)Resolve(type, place) : null;
                if (item == null) return false;
                RunNative(item, () => LootNative.OneShots[type].Retire(item));
                return true;
            });
        }

        private static Type OneShotType(string name)
        {
            foreach (Type type in LootNative.OneShots.Keys) if (type.Name == name) return type;
            return null;
        }

        private Component Resolve(Type type, LootPlace place)
        {
            UnityEngine.Object[] objects = UnityEngine.Object.FindObjectsOfType(type);
            _candidates.Clear();
            for (int i = 0; i < objects.Length; i++) _candidates.Add(LootNative.Describe((Component)objects[i]));
            int match = PlaceLedger.Match(place, _candidates);
            return match < 0 ? null : (Component)objects[match];
        }

        // The partner may be ahead of us: the room is announced before all of its objects have started.
        private void Try(Func<bool> attempt)
        {
            if (!attempt()) _retries.Add(new Retry { Attempt = attempt, Deadline = Time.unscaledTime + RetryForSeconds });
        }

        // ---------------- CHESTS ----------------

        /// <summary>The host's chest rolls. The client's waits for the result, then plays the native reveal with it.</summary>
        public bool BeforeChestReveal(Interaction_Chest chest)
        {
            if (LootNative.IsRevealing(chest)) return true;
            if (Host || !_runtime.Session.IsActive)
            {
                TrackChest(chest, sent: false);
                return true;
            }
            if (_allowedChest == chest || !Connected || !PartnerHere) return true;
            for (int i = 0; i < _chestOrders.Count; i++)
            {
                if (_chestOrders[i].Chest != chest) continue;
                ChestOpening opening = _chestOrders[i].Opening;
                _chestOrders.RemoveAt(i);
                OpenChest(chest, opening);
                return false;
            }
            _waitingChests.Add(chest);
            return false;
        }

        /// <summary>A boss chest opens in both games by itself; a player who joins afterwards has to find it open.</summary>
        public void OnBossChest(Interaction_Chest chest)
        {
            if (Host) TrackChest(chest, sent: true);
        }

        private void TrackChest(Interaction_Chest chest, bool sent)
        {
            if (!TryGetScope(out WeaponRoomScope scope)) return;
            _chests.Add(new ChestEntry { Chest = chest, Scope = scope, Place = LootNative.Describe(chest), Sent = sent });
        }

        private static ChestOpening DescribeChest(ChestEntry entry, bool past) => new ChestOpening
        {
            Scope = entry.Scope,
            Place = entry.Place,
            Content = LootNative.ReadContent(entry.Chest),
            Reward = LootNative.ReadReward(entry.Chest),
            Past = past
        };

        private void ClientHandleChest(ChestOpening opening)
        {
            Try(() =>
            {
                Interaction_Chest chest = IsHere(opening.Scope) ? (Interaction_Chest)Resolve(typeof(Interaction_Chest), opening.Place) : null;
                // Its model loads separately.
                if (chest == null || chest.Spine == null || chest.Spine.AnimationState == null) return false;
                if (LootNative.IsRevealing(chest)) return true;
                if (opening.Past || _waitingChests.Remove(chest)) OpenChest(chest, opening);
                else _chestOrders.Add(new ChestOrder { Chest = chest, Opening = opening, Deadline = Time.unscaledTime + ChestPatienceSeconds });
                return true;
            });
        }

        private void OpenChest(Interaction_Chest chest, ChestOpening opening)
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            switch (opening.Content)
            {
                case ChestContent.Relic:
                    LootNative.RevealRelic(chest);
                    return;
                case ChestContent.Reward when opening.Past:
                    LootNative.ShowOpened(chest);
                    return;
                case ChestContent.Reward:
                    _chestResults.Add(new ChestResult { Chest = chest, Reward = opening.Reward, HadRelic = biome.HasSpawnedRelic });
                    LootNative.WriteReward(chest, opening.Reward);
                    // Keeps the native reveal from rolling a relic of its own.
                    biome.HasSpawnedRelic = true;
                    break;
            }
            _allowedChest = chest;
            try { chest.Reveal(); }
            finally { _allowedChest = null; }
        }

        private void TickChests(float now)
        {
            for (int i = _chests.Count - 1; i >= 0; i--)
            {
                ChestEntry entry = _chests[i];
                if (entry.Chest == null)
                {
                    _chests.RemoveAt(i);
                    continue;
                }
                if (entry.Sent || !LootNative.IsRevealed(entry.Chest)) continue;
                entry.Sent = true;
                if (PartnerHere) _send(DescribeChest(entry, past: false).Serialize(), DeliveryMode.ReliableOrdered);
            }
            for (int i = _chestOrders.Count - 1; i >= 0; i--)
            {
                ChestOrder order = _chestOrders[i];
                if (order.Chest != null && now < order.Deadline) continue;
                // This game still counts an enemy the host has already seen die.
                _chestOrders.RemoveAt(i);
                if (order.Chest != null && !LootNative.IsRevealing(order.Chest)) OpenChest(order.Chest, order.Opening);
            }
            for (int i = _chestResults.Count - 1; i >= 0; i--)
            {
                ChestResult result = _chestResults[i];
                if (result.Chest != null && !LootNative.IsRevealed(result.Chest)) continue;
                _chestResults.RemoveAt(i);
                if (BiomeGenerator.Instance != null) BiomeGenerator.Instance.HasSpawnedRelic = result.HadRelic;
                if (result.Chest != null) LootNative.WriteReward(result.Chest, result.Reward);
            }
        }

        // ---------------- SHOPS ----------------

        public void OnShopStarted(shopKeeperManager shop)
        {
            for (int i = 0; i < _shops.Count; i++) if (_shops[i].Shop == shop) return;
            _shops.Add(new ShopEntry { Shop = shop });
        }

        private bool BeforePurchase(Interaction_BuyItem goods)
        {
            // Vanilla explains by itself that the player is broke.
            if (goods.Activated || goods.itemForSale == null || goods.GetCost() > Inventory.GetItemQuantity(goods.itemForSale.costType)) return true;
            if (!FindSlot(goods, out ShopEntry entry, out int slot)) return true;
            if (Host)
            {
                return _sales.Sell(ShopLedger.Key(entry.Scope, entry.Place, slot), (int)goods.itemForSale.costType, goods.GetCost(),
                    Inventory.GetItemQuantity(goods.itemForSale.costType), toPartner: false, Time.unscaledTimeAsDouble) == LootOutcome.Granted;
            }
            ClaimPlace(goods, new LootPlaceClaim
            {
                Scope = entry.Scope,
                Place = entry.Place,
                Slot = slot,
                CostType = (int)goods.itemForSale.costType,
                Cost = goods.GetCost()
            });
            return false;
        }

        private LootOutcome JudgePurchase(LootPlaceClaim claim)
        {
            ShopEntry entry = FindShop(claim.Scope, claim.Place);
            int costType = claim.CostType;
            int cost = claim.Cost;
            LootPlace place = claim.Place;
            if (entry != null)
            {
                place = entry.Place;
                if (claim.Slot >= entry.Known.Length) return LootOutcome.Unknown;
                GameObject slot = entry.Shop.itemSlots[claim.Slot];
                if (!LootNative.ReadSlot(slot).ForSale) return LootOutcome.AlreadyTaken;
                Interaction_BuyItem goods = slot.GetComponent<Interaction_BuyItem>();
                costType = (int)goods.itemForSale.costType;
                cost = goods.GetCost();
            }
            LootOutcome outcome = _sales.Sell(ShopLedger.Key(claim.Scope, place, claim.Slot), costType, cost,
                Inventory.GetItemQuantity((InventoryItem.ITEM_TYPE)costType), toPartner: true, Time.unscaledTimeAsDouble);
            if (outcome == LootOutcome.Granted && entry != null)
            {
                LootNative.WriteSlot(entry.Shop.itemSlots[claim.Slot], default);
                entry.Known[claim.Slot] = default;
                if (entry.Shop.BoughtItemBark != null)
                {
                    if (entry.Shop.NormalBark != null) entry.Shop.NormalBark.SetActive(false);
                    entry.Shop.BoughtItemBark.SetActive(true);
                }
            }
            return outcome;
        }

        private void HandleShopSlot(WeaponRoomScope scope, LootPlace place, int slot, ShopSlotState state)
        {
            if (slot < 0) return;
            if (Host && state.ForSale) _sales.Restock(ShopLedger.Key(scope, place, slot));
            Try(() =>
            {
                ShopEntry entry = IsHere(scope) ? FindShop(scope, place) : null;
                if (entry == null) return false;
                if (slot >= entry.Known.Length) return true;
                GameObject shelf = entry.Shop.itemSlots[slot];
                // Never pull goods away from a purchase that is playing here.
                Interaction_BuyItem goods = shelf != null ? shelf.GetComponent<Interaction_BuyItem>() : null;
                if (goods != null && goods.Activated && shelf.activeSelf) return true;
                if (Host && state.ForSale) _sales.Restock(ShopLedger.Key(entry.Scope, entry.Place, slot));
                if (!entry.Known[slot].Equals(state)) LootNative.WriteSlot(shelf, state);
                entry.Known[slot] = LootNative.ReadSlot(shelf);
                return true;
            });
        }

        private void SendSlot(Interaction_BuyItem goods)
        {
            if (!FindSlot(goods, out ShopEntry entry, out int slot)) return;
            entry.Known[slot] = LootNative.ReadSlot(goods.gameObject);
            _send(LootPackets.BuildShopSlot(entry.Scope, entry.Place, slot, entry.Known[slot]), DeliveryMode.ReliableOrdered);
        }

        private bool FindSlot(Interaction_BuyItem goods, out ShopEntry entry, out int slot)
        {
            slot = -1;
            entry = null;
            if (goods.shopKeeperManager == null) return false;
            for (int i = 0; i < _shops.Count && entry == null; i++) if (_shops[i].Shop == goods.shopKeeperManager) entry = _shops[i];
            if (entry == null || !Open(entry)) return false;
            slot = Array.IndexOf(entry.Shop.itemSlots, goods.gameObject);
            return slot >= 0;
        }

        private ShopEntry FindShop(WeaponRoomScope scope, LootPlace place)
        {
            for (int i = 0; i < _shops.Count; i++)
            {
                ShopEntry entry = _shops[i];
                if (entry.Shop != null && entry.Shop.gameObject.activeInHierarchy && Open(entry)
                    && entry.Scope.Equals(scope) && PlaceLedger.SameSpot(entry.Place, place)) return entry;
            }
            return null;
        }

        // Shops start before their room is the current one, so they are described on first use.
        private bool Open(ShopEntry entry)
        {
            if (entry.Known != null) return true;
            if (!TryGetScope(out WeaponRoomScope scope)) return false;
            entry.Scope = scope;
            entry.Place = LootNative.Describe(entry.Shop);
            entry.Known = new ShopSlotState[entry.Shop.itemSlots.Length];
            for (int i = 0; i < entry.Known.Length; i++) entry.Known[i] = LootNative.ReadSlot(entry.Shop.itemSlots[i]);
            return true;
        }

        private void TickShops()
        {
            for (int i = _shops.Count - 1; i >= 0; i--)
            {
                ShopEntry entry = _shops[i];
                if (entry.Shop == null)
                {
                    _shops.RemoveAt(i);
                    continue;
                }
                if (!entry.Shop.gameObject.activeInHierarchy || !Open(entry)) continue;
                for (int slot = 0; slot < entry.Known.Length; slot++)
                {
                    ShopSlotState state = LootNative.ReadSlot(entry.Shop.itemSlots[slot]);
                    if (state.Equals(entry.Known[slot])) continue;
                    entry.Known[slot] = state;
                    // Restocked, e.g. by the decoration shop right after a sale.
                    if (Host && state.ForSale) _sales.Restock(ShopLedger.Key(entry.Scope, entry.Place, slot));
                    _send(LootPackets.BuildShopSlot(entry.Scope, entry.Place, slot, state), DeliveryMode.ReliableOrdered);
                }
            }
        }

        // ---------------- GAMBLING ----------------

        private GambleEntry Watch(Interaction item)
        {
            for (int i = 0; i < _gambles.Count; i++) if (_gambles[i].Item == item) return _gambles[i];
            if (!TryGetScope(out WeaponRoomScope scope)) return null;
            GambleEntry entry = new GambleEntry { Item = item, Scope = scope, Place = LootNative.Describe(item), Known = LootNative.ReadGamble(item) };
            _gambles.Add(entry);
            return entry;
        }

        /// <summary>The partner broke this shrine: its devotion and refilled fervour are theirs, only the empty shrine is shown.</summary>
        public bool BeforeShrineBreaks(Interaction_EntranceShrine shrine)
        {
            if (!PartnerPaysThisBreak) return true;
            LootNative.SetShrineSouls(shrine, 0);
            return false;
        }

        private void HandleGamble(WeaponRoomScope scope, LootPlace place, GambleState state)
        {
            Type type = Array.Find(LootNative.Gambles, candidate => candidate.Name == place.Type);
            if (type == null) return;
            Try(() =>
            {
                Interaction item = IsHere(scope) ? (Interaction)Resolve(type, place) : null;
                if (item == null) return false;
                LootNative.WriteGamble(item, state);
                GambleEntry entry = Watch(item);
                if (entry != null) entry.Known = LootNative.ReadGamble(item);
                return true;
            });
        }

        private void TickGambles()
        {
            for (int i = _gambles.Count - 1; i >= 0; i--)
            {
                GambleEntry entry = _gambles[i];
                if (entry.Item == null)
                {
                    _gambles.RemoveAt(i);
                    continue;
                }
                GambleState state = LootNative.ReadGamble(entry.Item);
                if (state.Equals(entry.Known)) continue;
                entry.Known = state;
                _send(LootPackets.BuildGamble(entry.Scope, entry.Place, state), DeliveryMode.ReliableOrdered);
            }
        }

        // ---------------- LIFECYCLE ----------------

        private void TickPlaces()
        {
            // Everything a menu paid for is in the save data; it must arrive before the partner may open the same menu.
            bool focused = !_runtime.InteractionSync.LocalFocus.Empty;
            if (_hadFocus && !focused) _runtime.CultState.Flush();
            _hadFocus = focused;

            float now = Time.unscaledTime;
            if (now >= _nextRetryAt && _retries.Count > 0)
            {
                _nextRetryAt = now + RetrySeconds;
                for (int i = _retries.Count - 1; i >= 0; i--)
                {
                    Retry retry = _retries[i];
                    if (retry.Attempt() || now > retry.Deadline) _retries.RemoveAt(i);
                }
            }
            if (now < _nextPlaceTickAt) return;
            _nextPlaceTickAt = now + PlaceTickSeconds;
            TickChests(now);
            TickShops();
            TickGambles();
        }

        /// <summary>Tells a partner who just walked in what is already used up here.</summary>
        private void DescribePlaces(WeaponRoomScope scope)
        {
            if (Host)
            {
                foreach (LootPlace place in _places.Taken(scope)) _send(LootPackets.BuildPlaceTaken(scope, place), DeliveryMode.ReliableOrdered);
                for (int i = 0; i < _chests.Count; i++)
                {
                    ChestEntry entry = _chests[i];
                    if (entry.Chest == null || !entry.Sent || !entry.Scope.Equals(scope)) continue;
                    _send(DescribeChest(entry, past: true).Serialize(), DeliveryMode.ReliableOrdered);
                }
            }
            for (int i = 0; i < _shops.Count; i++)
            {
                ShopEntry entry = _shops[i];
                if (entry.Shop == null || !entry.Shop.gameObject.activeInHierarchy || !Open(entry) || !entry.Scope.Equals(scope)) continue;
                for (int slot = 0; slot < entry.Known.Length; slot++)
                {
                    // The host's stock counts; the client only reports what it bought while alone.
                    if (Host || !entry.Known[slot].ForSale)
                    {
                        _send(LootPackets.BuildShopSlot(scope, entry.Place, slot, entry.Known[slot]), DeliveryMode.ReliableOrdered);
                    }
                }
            }
            for (int i = 0; i < _gambles.Count; i++)
            {
                GambleEntry entry = _gambles[i];
                if (entry.Item == null || !entry.Scope.Equals(scope)) continue;
                _send(LootPackets.BuildGamble(scope, entry.Place, entry.Known), DeliveryMode.ReliableOrdered);
            }
        }

        private void LeavePlaces()
        {
            RestoreChestDice();
            _chests.Clear();
            _chestOrders.Clear();
            _waitingChests.Clear();
            _shops.Clear();
            _gambles.Clear();
            _retries.Clear();
            _claimed = null;
            _placeClaimId = 0;
            _hadFocus = false;
        }

        private void ResetPlaces()
        {
            // Shops, statues and opened chests stay known: the next player to join has to find them as they are.
            RestoreChestDice();
            _chestOrders.Clear();
            _retries.Clear();
            _claimed = null;
            _placeClaimId = 0;
            _hadFocus = false;
            // Alone now: nobody will send the results these are waiting for.
            foreach (Interaction_Chest chest in new List<Interaction_Chest>(_waitingChests))
            {
                if (chest == null) continue;
                _allowedChest = chest;
                try { chest.Reveal(); }
                finally { _allowedChest = null; }
            }
            _waitingChests.Clear();
        }

        private void RestoreChestDice()
        {
            for (int i = 0; i < _chestResults.Count; i++)
            {
                if (BiomeGenerator.Instance != null) BiomeGenerator.Instance.HasSpawnedRelic = _chestResults[i].HadRelic;
            }
            _chestResults.Clear();
        }
    }
}
