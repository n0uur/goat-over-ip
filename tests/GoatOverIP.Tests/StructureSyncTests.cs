using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public class StructureSyncTests
    {
        private const int None = StructureRecord.None;
        private const int Farm = 10, Bed = 11, Tree = 12, Shrine = 13;

        private static StructureSite Site(int id, int x, int y, int size = 1, StructureLayer layer = StructureLayer.Building, int type = Farm) =>
            new StructureSite { Id = id, Type = type, Layer = layer, GridX = x, GridY = y, Width = size, Height = size, X = x, Y = y };

        private static StructureVerdict Judge(StructureBook book, StructureSite claim, int replaces, params StructureSite[] standing) =>
            book.Judge(claim, replaces, standing, out _);

        // ---------------- WHO GETS THE TILE ----------------

        [Fact]
        public void OnlyTheFirstOfTwoBuildingsGetsATile()
        {
            var book = new StructureBook();
            var standing = new List<StructureSite> { Site(1, 0, 0, 3) };

            Assert.Equal(StructureVerdict.Accepted, book.Judge(Site(100, 4, 4, 2), None, standing, out _));
            standing.Add(Site(100, 4, 4, 2));

            Assert.Equal(StructureVerdict.Blocked, book.Judge(Site(101, 5, 5, 2), None, standing, out _));
            Assert.Equal(StructureVerdict.Accepted, book.Judge(Site(102, 6, 4, 2), None, standing, out _));
        }

        [Fact]
        public void TheSameTileInAnotherBuildingGridIsFree()
        {
            StructureSite elsewhere = Site(1, 4, 4);
            elsewhere.RegionX = 50;
            Assert.Equal(StructureVerdict.Accepted, Judge(new StructureBook(), Site(100, 4, 4), None, elsewhere));
        }

        [Fact]
        public void BuildingsReplaceTreesButTreesDoNotGrowIntoBuildings()
        {
            var book = new StructureBook();
            StructureSite tree = Site(100, 2, 2, 1, StructureLayer.Obstruction, Tree);
            Assert.Equal(StructureVerdict.Accepted, Judge(book, Site(101, 2, 2), None, tree));
            Assert.Equal(StructureVerdict.Blocked, Judge(book, tree, None, Site(1, 2, 2)));
        }

        [Fact]
        public void AMealOnTheGroundNeitherBlocksNorIsBlocked()
        {
            StructureSite meal = Site(1, 2, 2, 1, StructureLayer.Loose);
            Assert.Equal(StructureVerdict.Accepted, Judge(new StructureBook(), Site(100, 2, 2), None, meal));
            meal.Id = 101;
            Assert.Equal(StructureVerdict.Accepted, Judge(new StructureBook(), meal, None, Site(1, 2, 2)));
        }

        [Fact]
        public void AnUpgradeStandsOnTheBuildingItReplaces()
        {
            var book = new StructureBook();
            StructureSite site = Site(100, 0, 0, 2);
            Assert.Equal(StructureVerdict.Accepted, Judge(book, site, 7, Site(7, 0, 0, 2), Site(8, 5, 5)));
            // The host demolished it in the meantime.
            Assert.Equal(StructureVerdict.Blocked, Judge(book, site, 7, Site(8, 5, 5)));
        }

        [Fact]
        public void AMovedBuildingMayOverlapItsOldPlaceButNotItsNeighbour()
        {
            var standing = new[] { Site(1, 0, 0, 2), Site(2, 4, 0, 2) };
            Assert.True(StructureBook.CanMove(Site(1, 1, 0, 2), standing));
            Assert.False(StructureBook.CanMove(Site(1, 3, 0, 2), standing));
        }

        // ---------------- MESSAGES THAT COME TWICE OR TOO LATE ----------------

        [Fact]
        public void ABuildMessageThatArrivesTwiceBuildsOnce()
        {
            StructureSite site = Site(100, 1, 1);
            Assert.Equal(StructureVerdict.Duplicate, Judge(new StructureBook(), site, None, site));
        }

        [Fact]
        public void ABuildMessageAfterItsRemovalBuildsNothing()
        {
            var book = new StructureBook();
            book.Removed(100);
            Assert.Equal(StructureVerdict.Gone, Judge(book, Site(100, 1, 1), None));
        }

        [Fact]
        public void AFinishedUpgradeMayReturnUnderTheOldId()
        {
            var book = new StructureBook();
            book.Removed(7);
            book.Added(7);
            Assert.False(book.WasRemoved(7));
        }

        // ---------------- ONE THING, TWO IDS ----------------

        [Fact]
        public void ASceneObjectBothMachinesCreatedKeepsTheHostsId()
        {
            var book = new StructureBook();
            StructureSite claim = Site(1000000001, 3, 3, 1, StructureLayer.Building, Shrine);
            claim.SceneObject = true;

            Assert.Equal(StructureVerdict.Twin, book.Judge(claim, None, new[] { Site(1, 0, 0), Site(5, 3, 3, 1, StructureLayer.Building, Shrine) }, out int hostId));
            Assert.Equal(5, hostId);
        }

        [Fact]
        public void TheSameBuildingPlacedByBothPlayersIsNotATwin()
        {
            Assert.Equal(StructureVerdict.Blocked, Judge(new StructureBook(), Site(100, 3, 3), None, Site(5, 3, 3)));
        }

        [Fact]
        public void ADeadFollowerHasOneBodyWhereverEachMachineDroppedIt()
        {
            StructureSite claim = Site(100, 3, 3, 1, StructureLayer.Loose), host = Site(5, 9, 9, 1, StructureLayer.Loose), other = host;
            claim.Corpse = host.Corpse = 42;
            other.Id = 6;
            other.Corpse = 43;
            Assert.Equal(StructureVerdict.Twin, new StructureBook().Judge(claim, None, new[] { other, host }, out int hostId));
            Assert.Equal(5, hostId);
        }

        // ---------------- AFTER JOINING ----------------

        private static StructureManifestEntry Entry(int id, int type = Farm, float x = 0f) => new StructureManifestEntry { Id = id, Type = type, X = x };

        private static (List<int> surplus, List<int> wanted) Reconcile(StructureClaims claims, StructureManifestEntry[] host, StructureManifestEntry[] local)
        {
            var surplus = new List<int>();
            var wanted = new List<int>();
            claims.Reconcile(host, local, surplus, wanted);
            return (surplus, wanted);
        }

        [Fact]
        public void AManifestFindsWhatWasBuiltMovedReplacedAndRemovedWhileThePartnerLoaded()
        {
            var host = new[] { Entry(1), Entry(2, Farm, 5f), Entry(3, Bed), Entry(4) };
            var local = new[] { Entry(1), Entry(2, Farm, 2f), Entry(3, Farm), Entry(9) };
            (List<int> surplus, List<int> wanted) = Reconcile(new StructureClaims(), host, local);
            Assert.Equal(new[] { 9 }, surplus);
            Assert.Equal(new[] { 2, 3, 4 }, wanted);
        }

        [Fact]
        public void AnOlderManifestDoesNotUndoWhatThePlayerJustDid()
        {
            var claims = new StructureClaims();
            claims.Built(100);
            claims.Removed(1);
            (List<int> surplus, List<int> wanted) = Reconcile(claims, new[] { Entry(1), Entry(2) }, new[] { Entry(2), Entry(100) });
            Assert.Empty(surplus);
            Assert.Empty(wanted);

            // Once the host has answered, its word counts again.
            claims.SettleBuild(100);
            claims.SettleRemoval(1);
            (surplus, wanted) = Reconcile(claims, new[] { Entry(1), Entry(2) }, new[] { Entry(2), Entry(100) });
            Assert.Equal(new[] { 100 }, surplus);
            Assert.Equal(new[] { 1 }, wanted);
        }

        // ---------------- IN THE PLAYER'S HANDS ----------------

        [Fact]
        public void ChangesToAHeldBuildingWaitInOrderWhileOthersPass()
        {
            var held = new HeldChanges<string>();
            Assert.True(held.Hold(1, true, "move"));
            Assert.False(held.Hold(2, false, "other"));
            // Already let go, but the earlier change has not been applied yet.
            Assert.True(held.Hold(1, false, "remove"));

            Assert.Empty(held.Release(id => id == 1));
            Assert.Equal(new[] { "move", "remove" }, held.Release(id => false));
            Assert.False(held.Hold(1, false, "later"));
        }

        // ---------------- SHARED WORK ----------------

        [Fact]
        public void TwoLastHitsAtTheSameTimeFinishATreeOnce()
        {
            float progress = 8f;
            Assert.Equal(StructureWorkOutcome.Progress, SharedWork.Hit(ref progress, 1f, 10f));
            Assert.Equal(StructureWorkOutcome.Finished, SharedWork.Hit(ref progress, 1f, 10f));
            Assert.Equal(StructureWorkOutcome.Gone, SharedWork.Hit(ref progress, 1f, 10f));
            Assert.Equal(10f, progress);
        }

        [Fact]
        public void ACropNobodyElseSeesIsPickedOncePerGrowth()
        {
            var work = new SharedWork();
            Assert.Equal(StructureWorkOutcome.Progress, work.HitUnseen(3, true, 6f, 10f, out float progress));
            Assert.Equal(6f, progress);
            Assert.Equal(StructureWorkOutcome.Finished, work.HitUnseen(3, true, 6f, 10f, out _));
            Assert.Equal(StructureWorkOutcome.Gone, work.HitUnseen(3, false, 6f, 10f, out _));
            // The next crop on this plot starts from nothing.
            Assert.Equal(StructureWorkOutcome.Progress, work.HitUnseen(3, true, 6f, 10f, out _));
        }

        [Fact]
        public void HitsShowAtOnceUntilTheHostHasCountedThem()
        {
            var swings = new WorkPrediction<string>();
            int first = swings.Add("tree", 2f);
            swings.Add("tree", 2f);
            swings.Add("rock", 5f);
            Assert.Equal(4f, swings.Waiting("tree"));

            Assert.True(swings.Take(first, out string target));
            Assert.Equal("tree", target);
            Assert.Equal(2f, swings.Waiting("tree"));
            Assert.False(swings.Take(first, out _));
        }

        // ---------------- PACKETS ----------------

        private static NetReader Body(byte[] packet, out PacketType type)
        {
            var reader = new NetReader(packet);
            type = reader.ReadPacketType();
            return reader;
        }

        [Fact]
        public void ARecordKeepsItsDataAndWhatItReplaces()
        {
            NetWriter w = StructurePacket.Begin(false, StructureMessage.Records);
            StructurePacket.WriteRecords(w, new[]
            {
                new StructureRecord { Flags = StructureRecordFlags.Paid | StructureRecordFlags.Animate, ReplacesId = 7, Data = new byte[] { 1, 2, 3 } }
            });
            NetReader r = Body(w.ToArray(), out PacketType type);
            Assert.Equal(PacketType.StructureBuildRequest, type);
            Assert.Equal(StructureMessage.Records, StructurePacket.ReadMessage(r, true));
            StructureRecord record = Assert.Single(StructurePacket.ReadRecords(r));
            Assert.Equal(7, record.ReplacesId);
            Assert.True(record.Has(StructureRecordFlags.Paid));
            Assert.False(record.Has(StructureRecordFlags.SceneObject));
            Assert.Equal(new byte[] { 1, 2, 3 }, record.Data);
            Assert.False(r.HasMore);
        }

        [Fact]
        public void ATwinVerdictCarriesTheHostsRecord()
        {
            var w = new NetWriter();
            new StructureJudgement { Id = 100, Verdict = StructureVerdict.Twin, HostId = 5, HostData = new byte[] { 9 } }.WriteTo(w);
            StructureJudgement read = StructureJudgement.ReadFrom(new NetReader(w.ToArray()));
            Assert.Equal(100, read.Id);
            Assert.Equal(5, read.HostId);
            Assert.Equal(new byte[] { 9 }, read.HostData);
        }

        [Theory]
        [InlineData(StructureMessage.Verdict)]
        [InlineData(StructureMessage.Manifest)]
        [InlineData(StructureMessage.WorkResult)]
        public void TheClientCannotSpeakForTheHost(StructureMessage message)
        {
            NetReader r = Body(StructurePacket.Begin(false, message).ToArray(), out _);
            Assert.Throws<InvalidDataException>(() => StructurePacket.ReadMessage(r, true));
        }

        [Fact]
        public void ImpossibleCountsAreRefusedBeforeAnythingIsAllocated()
        {
            var w = new NetWriter();
            w.WriteInt32(1);
            w.WriteInt32(int.MaxValue);
            Assert.Throws<InvalidDataException>(() => StructurePacket.ReadManifest(new NetReader(w.ToArray()), out _));
            Assert.Throws<InvalidDataException>(() => StructurePacket.ReadRequest(new NetReader(w.ToArray()), out _));

            var removals = new NetWriter();
            removals.WriteUInt16(200);
            Assert.Throws<InvalidDataException>(() => StructurePacket.ReadRemovals(new NetReader(removals.ToArray())));
        }

        [Theory]
        [InlineData(-1f)]
        [InlineData(1000000f)]
        [InlineData(float.NaN)]
        public void ImpossibleHitsAreRefused(float amount)
        {
            var w = new NetWriter();
            new StructureWork { Sequence = 1, Action = StructureWorkAction.Hit, Amount = amount }.WriteTo(w);
            Assert.Throws<InvalidDataException>(() => StructureWork.ReadFrom(new NetReader(w.ToArray())));
        }
    }
}
