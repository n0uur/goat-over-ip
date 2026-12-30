using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class LootSyncTests
    {
        private const byte Host = ProtocolConstants.HostPlayerId;
        private const byte Client = ProtocolConstants.FirstClientPlayerId;
        private const int Coins = 20;

        private static readonly WeaponRunScope Run = new WeaponRunScope(8, 1234, 1);
        private static readonly WeaponRoomScope Room = new WeaponRoomScope(Run, 2, -1);
        private static readonly WeaponRoomScope NextRoom = new WeaponRoomScope(Run, 3, -1);
        private static readonly WeaponRoomScope Base = new WeaponRoomScope(new WeaponRunScope(1, 0, 0), 0, 0);

        private static LootPlace Place(string path, float x = 0f, string type = "Interaction_Chest") =>
            new LootPlace { Type = type, Path = path, X = x, Y = 5f };

        private static LootItem Gold(int id, int quantity = 1) => new LootItem
        {
            Id = id,
            Flags = LootFlags.AddToInventory | LootFlags.MagnetToPlayer,
            Prefab = "Prefabs/Resources/Black Gold",
            Type = Coins,
            Quantity = quantity
        };

        private static NetReader Open(byte[] packet, LootMessage expected)
        {
            NetReader r = new NetReader(packet);
            Assert.Equal(PacketType.LootSync, r.ReadPacketType());
            Assert.Equal((byte)expected, r.ReadByte());
            return r;
        }

        // ---------------- ITEMS ----------------

        [Fact]
        public void BothPlayersGrabTheSameItem_OnlyTheFirstGetsIt()
        {
            LootLedger ledger = new LootLedger();
            int id = ledger.NextId(host: true);
            ledger.Add(id);

            Assert.Equal(LootOutcome.Granted, ledger.Take(id));
            Assert.Equal(LootOutcome.AlreadyTaken, ledger.Take(id));
        }

        [Fact]
        public void RepeatedSpawnMessage_DoesNotBringATakenItemBack()
        {
            LootLedger ledger = new LootLedger();
            Assert.True(ledger.Add(5));
            Assert.False(ledger.Add(5));

            ledger.Take(5);

            Assert.False(ledger.Add(5));
            Assert.Equal(LootOutcome.AlreadyTaken, ledger.Take(5));
        }

        [Fact]
        public void ClaimArrivingAfterTheItemTimedOut_IsRefused()
        {
            LootLedger ledger = new LootLedger();
            ledger.Add(5);
            ledger.Close(5);

            Assert.Equal(LootOutcome.AlreadyTaken, ledger.Take(5));
            Assert.Equal(LootOutcome.Unknown, ledger.Take(6));
        }

        [Fact]
        public void EachSideAnnouncesOnlyItsOwnItems_OrOnesTheOtherAlreadyKnows()
        {
            LootLedger host = new LootLedger();
            int hostItem = host.NextId(host: true);
            host.Add(hostItem);

            Assert.True(host.MayAnnounce(-1, senderIsHost: false));
            Assert.False(host.MayAnnounce(hostItem + 1, senderIsHost: false));
            // The host left the room and comes back; the client describes what still lies there.
            Assert.True(host.MayAnnounce(hostItem, senderIsHost: false));
        }

        [Fact]
        public void PartnerLeavesBeforeBankingAnItem_ItIsReturnedOnce()
        {
            LootLedger ledger = new LootLedger();
            for (int id = 1; id <= 3; id++) ledger.Add(id);
            ledger.Take(1);
            ledger.Owe(Gold(1, quantity: 7));
            ledger.Take(2);
            ledger.Owe(Gold(2));
            ledger.Settle(2);

            LootItem owed = Assert.Single(ledger.Disconnect());

            Assert.Equal(1, owed.Id);
            Assert.Equal(7, owed.Quantity);
            Assert.Empty(ledger.Disconnect());
        }

        [Fact]
        public void ItemsOnTheGroundAtADisconnect_GetFreshIdsForTheNextPlayer()
        {
            LootLedger ledger = new LootLedger();
            int before = ledger.NextId(host: true);
            ledger.Add(before);

            ledger.Disconnect();
            int after = ledger.NextId(host: true);

            Assert.NotEqual(before, after);
            Assert.True(ledger.Add(after));
            // A claim still in flight from the old connection must not hit the new item.
            Assert.Equal(LootOutcome.Unknown, ledger.Take(before));
        }

        [Theory]
        [InlineData(6f, 7f, true)]
        [InlineData(90f, 100f, true)]
        [InlineData(40f, 7f, false)]
        public void Reach_FollowsTheMagnetOfTheItem(float distance, float magnet, bool reachable)
        {
            Assert.Equal(reachable, LootRules.InReach(distance, magnet));
        }

        // ---------------- CHESTS AND CHOICES ----------------

        [Fact]
        public void ChestOpenedByBoth_PaysOnce()
        {
            PlaceLedger places = new PlaceLedger();

            Assert.Equal(LootOutcome.Granted, places.Take(Room, Place("Chest"), Client, now: 1));
            Assert.Equal(LootOutcome.AlreadyTaken, places.Take(Room, Place("Chest", x: 0.2f), Host, now: 1.1));
        }

        [Fact]
        public void NeighbouringChoicesWithTheSameName_AreDifferentPlaces()
        {
            PlaceLedger places = new PlaceLedger();
            places.Take(Room, Place("Choices/Option"), Host, now: 1);

            Assert.Equal(LootOutcome.Granted, places.Take(Room, Place("Choices/Option", x: 2f), Client, now: 1));
            Assert.Equal(1, PlaceLedger.Match(Place("Choices/Option", x: 2.1f), new[] { Place("Choices/Option"), Place("Choices/Option", x: 2f) }));
            Assert.Equal(-1, PlaceLedger.Match(Place("Choices/Option", x: 9f), new[] { Place("Choices/Option") }));
        }

        [Fact]
        public void InterruptedReading_CanBeRestartedByTheSamePlayerOnly()
        {
            PlaceLedger places = new PlaceLedger();
            LootPlace table = Place("Tarot", type: "Interaction_Tarot");
            places.Take(Room, table, Client, now: 1);

            Assert.Equal(LootOutcome.Granted, places.Take(Room, table, Client, now: 60));
            Assert.Equal(LootOutcome.AlreadyTaken, places.Take(Room, table, Host, now: 61));
        }

        [Fact]
        public void UsedPlaces_AreListedForAPlayerEnteringThatDungeonRoom()
        {
            PlaceLedger places = new PlaceLedger();
            places.Take(Room, Place("Statue"), Host, now: 1);
            places.Take(NextRoom, Place("Statue"), Host, now: 2);

            Assert.Equal("Statue", Assert.Single(places.Taken(Room)).Path);
        }

        [Fact]
        public void OutsideDungeons_AnOfferComesBackLater()
        {
            PlaceLedger places = new PlaceLedger();
            places.Take(Base, Place("Helob"), Host, now: 0);

            Assert.Equal(LootOutcome.AlreadyTaken, places.Take(Base, Place("Helob"), Client, now: 1));
            Assert.Empty(places.Taken(Base));
            Assert.Equal(LootOutcome.Granted, places.Take(Base, Place("Helob"), Client, now: PlaceLedger.OutsideRunSeconds + 1));
        }

        // ---------------- SHOPS ----------------

        [Fact]
        public void LastShopItemBoughtByBoth_IsSoldAndPaidOnce()
        {
            ShopLedger shop = new ShopLedger();
            string slot = ShopLedger.Key(Room, Place("Shop"), 0);

            Assert.Equal(LootOutcome.Granted, shop.Sell(slot, Coins, cost: 10, purse: 100, toPartner: true, now: 0));
            Assert.Equal(LootOutcome.AlreadyTaken, shop.Sell(slot, Coins, cost: 10, purse: 100, toPartner: false, now: 0.1));
        }

        [Fact]
        public void CoinsPromisedToThePartner_CannotBeSpentTwice()
        {
            ShopLedger shop = new ShopLedger();
            string first = ShopLedger.Key(Room, Place("Shop"), 0);
            string second = ShopLedger.Key(Room, Place("Shop"), 1);
            shop.Sell(first, Coins, cost: 10, purse: 15, toPartner: true, now: 0);

            Assert.Equal(LootOutcome.CannotAfford, shop.Sell(second, Coins, cost: 10, purse: 15, toPartner: false, now: 0.1));
            // A refusal leaves the item on the shelf.
            Assert.Equal(LootOutcome.Granted, shop.Sell(second, Coins, cost: 10, purse: 15, toPartner: false, now: ShopLedger.PaymentSeconds + 1));
        }

        [Fact]
        public void RestockedSlot_SellsAgain()
        {
            ShopLedger shop = new ShopLedger();
            string slot = ShopLedger.Key(Base, Place("Decorations"), 2);
            shop.Sell(slot, Coins, cost: 1, purse: 5, toPartner: false, now: 0);
            shop.Restock(slot);

            Assert.Equal(LootOutcome.Granted, shop.Sell(slot, Coins, cost: 1, purse: 5, toPartner: true, now: 1));
        }

        [Fact]
        public void EmptySlots_AreEqualWhateverTheyHeld()
        {
            ShopSlotState sold = new ShopSlotState { Item = 7, Cost = 3 };
            Assert.True(sold.Equals(default));
            Assert.False(new ShopSlotState { ForSale = true, Item = 7, Cost = 3 }.Equals(new ShopSlotState { ForSale = true, Item = 7, Cost = 4 }));
        }

        // ---------------- TAROT AND RELICS ----------------

        [Fact]
        public void CardDiff_CountsCopiesAndUpgrades()
        {
            List<LootCard> removed = new List<LootCard>();
            List<LootCard> added = new List<LootCard>();

            LootRules.DiffCards(
                new[] { new LootCard(1, 0), new LootCard(1, 0), new LootCard(2, 0) },
                new[] { new LootCard(1, 0), new LootCard(2, 1) },
                removed, added);

            Assert.Equal(new[] { new LootCard(1, 0), new LootCard(2, 0) }, removed);
            Assert.Equal(new[] { new LootCard(2, 1) }, added);
        }

        [Fact]
        public void RelicActivation_CountsOnceAndOnlyForTheCarriedRelic()
        {
            RelicGate gate = new RelicGate();
            RelicUse use = new RelicUse { Sequence = 1, Scope = Room, Relic = 40 };

            Assert.True(gate.Accept(use, Room, partnerRelic: 40, anyRelicAllowed: false, knockedOut: false));
            Assert.False(gate.Accept(use, Room, partnerRelic: 40, anyRelicAllowed: false, knockedOut: false));

            use.Sequence = 2;
            Assert.False(gate.Accept(use, Room, partnerRelic: 41, anyRelicAllowed: false, knockedOut: false));
            use.Sequence = 3;
            Assert.True(gate.Accept(use, Room, partnerRelic: 41, anyRelicAllowed: true, knockedOut: false));
            use.Sequence = 4;
            Assert.False(gate.Accept(use, NextRoom, partnerRelic: 40, anyRelicAllowed: false, knockedOut: false));
            use.Sequence = 5;
            Assert.False(gate.Accept(use, Room, partnerRelic: 40, anyRelicAllowed: false, knockedOut: true));
        }

        [Fact]
        public void SharedDice_DependOnPlaceAndPurpose_AndOnTheDayOnlyOutsideRuns()
        {
            int seed = LootRules.Seed("Dungeon1_1", 1234, 10, 2, -1, "0.Shop/", "Start");

            Assert.Equal(seed, LootRules.Seed("Dungeon1_1", 1234, 11, 2, -1, "0.Shop/", "Start"));
            Assert.NotEqual(seed, LootRules.Seed("Dungeon1_1", 1234, 10, 2, -1, "1.Shop/", "Start"));
            Assert.NotEqual(seed, LootRules.Seed("Dungeon1_1", 1234, 10, 2, -1, "0.Shop/", "Discount"));
            Assert.NotEqual(LootRules.Seed("Base", 0, 10, 0, 0, "Shop", "Start"), LootRules.Seed("Base", 0, 11, 0, 0, "Shop", "Start"));
        }

        // ---------------- WIRE ----------------

        [Fact]
        public void SpawnBatch_RoundTripsEveryField()
        {
            LootItem relic = Gold(-3);
            relic.X = 1.5f;
            relic.Y = -2.5f;
            relic.Z = -1f;
            relic.Speed = 4f;
            relic.Angle = 270f;
            relic.MagnetDistance = 100f;
            relic.Extras = new[] { 44, 0, -1 };
            relic.Text = "Wombat";
            NetReader r = Open(LootPackets.BuildSpawn(Room, new[] { Gold(1), relic }, 1, 1), LootMessage.Spawn);

            Assert.Equal(Room, WeaponRoomScope.ReadFrom(r));
            LootItem read = Assert.Single(LootPackets.ReadItems(r));

            Assert.False(r.HasMore);
            Assert.Equal(-3, read.Id);
            Assert.Equal(relic.Flags, read.Flags);
            Assert.Equal(relic.Prefab, read.Prefab);
            Assert.Equal((relic.X, relic.Y, relic.Z), (read.X, read.Y, read.Z));
            Assert.Equal((relic.Speed, relic.Angle, relic.MagnetDistance), (read.Speed, read.Angle, read.MagnetDistance));
            Assert.Equal(relic.Extras, read.Extras);
            Assert.Equal("Wombat", read.Text);
        }

        [Fact]
        public void PlaceClaim_RoundTrips()
        {
            LootPlaceClaim claim = new LootPlaceClaim { ClaimId = 9, Scope = Room, Place = Place("Shop", x: 3f), Slot = 2, CostType = Coins, Cost = 15 };
            LootPlaceClaim read = LootPlaceClaim.ReadFrom(Open(claim.Serialize(), LootMessage.PlaceClaim));

            Assert.Equal((9, 2, Coins, 15), (read.ClaimId, read.Slot, read.CostType, read.Cost));
            Assert.Equal(Room, read.Scope);
            Assert.True(PlaceLedger.SameSpot(claim.Place, read.Place));
        }

        [Fact]
        public void ShopSlot_RoundTrips()
        {
            ShopSlotState state = new ShopSlotState
            {
                ForSale = true, Decoration = true, Card = 3, DecorationType = 200, Item = 5, CostType = Coins, Cost = 25,
                Quantity = 4, OnSale = true, SaleTenths = 3
            };
            NetReader r = Open(LootPackets.BuildShopSlot(Base, Place("Shop"), 1, state), LootMessage.ShopSlot);
            WeaponRoomScope.ReadFrom(r);
            LootPlace.ReadFrom(r);

            Assert.Equal(1, r.ReadInt32());
            Assert.Equal(state, ShopSlotState.ReadFrom(r));
            Assert.False(r.HasMore);
        }

        [Fact]
        public void Trinkets_RoundTripBothLists()
        {
            LootCard[] held = { new LootCard(3, 1) };
            LootCard[] found = { new LootCard(3, 1), new LootCard(8, 0) };
            NetReader r = Open(LootPackets.BuildTrinkets(held, found), LootMessage.Trinkets);

            Assert.Equal(held, LootPackets.ReadCards(r));
            Assert.Equal(found, LootPackets.ReadCards(r));
        }

        [Fact]
        public void CorruptCounts_AreRejectedBeforeAnythingIsAllocated()
        {
            Assert.Throws<InvalidDataException>(() => LootPackets.ReadItems(new NetReader(new byte[] { 255 })));
            Assert.Throws<InvalidDataException>(() => LootPackets.ReadCards(new NetReader(new byte[] { 255, 255 })));
        }

        [Fact]
        public void ItemWithoutAnId_IsRejected()
        {
            NetReader r = Open(LootPackets.BuildSpawn(Room, new[] { Gold(0) }, 0, 1), LootMessage.Spawn);
            WeaponRoomScope.ReadFrom(r);

            Assert.Throws<InvalidDataException>(() => LootPackets.ReadItems(r));
        }

        [Fact]
        public void OnlyTheHostDecides()
        {
            LootMessage[] decisions = { LootMessage.ClaimResult, LootMessage.Taken, LootMessage.PlaceResult, LootMessage.PlaceTaken, LootMessage.ChestOpened };
            Assert.All(decisions, message => Assert.False(LootPackets.IsForRole(message, receiverIsHost: true)));
            Assert.All(new[] { LootMessage.Claim, LootMessage.PlaceClaim, LootMessage.Settled },
                message => Assert.False(LootPackets.IsForRole(message, receiverIsHost: false)));
            Assert.False(LootPackets.IsForRole((LootMessage)200, receiverIsHost: true));
        }
    }
}
