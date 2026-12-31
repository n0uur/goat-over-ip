using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using Xunit;

namespace GoatOverIP.Tests
{
    public class WorldReplicationTests
    {
        [Fact]
        public void ResyncPreservesReservationsAndSeparatesLootOfSameType()
        {
            var writer = InventorySnapshot.Begin(true, 2, 3, 4, 5);
            new InventoryRow(12, 9, 2, false, change: -3).Write(writer);
            new InventoryRow(12, 4, 0, true).Write(writer);
            var reader = new NetReader(writer.ToArray());
            reader.ReadPacketType();
            var items = new Dictionary<(int, bool), InventoryRow>();
            InventorySnapshot.Apply(reader, (full, souls, stones, points) =>
            {
                Assert.True(full);
                Assert.Equal((3, 4, 5), (souls, stones, points));
            }, row => items[(row.Type, row.Dungeon)] = row);
            Assert.Equal(7, items[(12, false)].Quantity - items[(12, false)].Reserved);
            Assert.Equal(4, items[(12, true)].Quantity);
            Assert.Equal((-3, 0), (items[(12, false)].Change, items[(12, true)].Change));
        }

        [Fact]
        public void TruncatedResyncDoesNotClearExistingBag()
        {
            var writer = InventorySnapshot.Begin(true, 2, 0, 0, 0);
            new InventoryRow(12, 9, 2, false).Write(writer);
            var reader = new NetReader(writer.ToArray());
            reader.ReadPacketType();
            var items = new List<int> { 99 };
            Assert.Throws<InvalidDataException>(() => InventorySnapshot.Apply(reader, (_, _, _, _) => items.Clear(), x => items.Add(x.Type)));
            Assert.Equal(new[] { 99 }, items);
        }

        [Theory]
        [InlineData(3, 2, -2, 0, false)]
        [InlineData(3, 2, -2, -2, true)]
        [InlineData(4, 1, 0, 4, false)]
        [InlineData(4, 1, 0, 3, true)]
        [InlineData(0, 0, -1, 0, false)]
        [InlineData(int.MaxValue, 0, 1, 0, false)]
        public void SharedSpendCannotUseReservedMaterials(int qty, int reserved, int change, int reserveChange, bool accepted) =>
            Assert.Equal(accepted, InventorySnapshot.CanApply(qty, reserved, change, reserveChange));

        [Theory]
        [InlineData(PacketType.InventorySync)]
        [InlineData(PacketType.RoomTransitionCommit)]
        [InlineData(PacketType.CrusadeStart)]
        [InlineData(PacketType.PlayerReviveCommit)]
        [InlineData(PacketType.PauseAuthority)]
        [InlineData(PacketType.StructureRemoved)]
        public void OnlyCurrentHostCanCommitStateAfterLoad(PacketType type)
        {
            var session = new SessionState { Role = SessionRole.Client, HostPeerId = 4, Phase = ConnectionPhase.LoadingWorld };
            session.AddOrUpdateRemote(new RemotePlayerInfo { PlayerId = 0, PeerId = 4 });
            Assert.False(SessionPackets.Accept(session, 4, type));
            session.Phase = ConnectionPhase.InGame;
            Assert.True(SessionPackets.Accept(session, 4, type));
            Assert.False(SessionPackets.Accept(session, 9, type));
            session.Role = SessionRole.Host;
            Assert.False(SessionPackets.Accept(session, 4, type));
        }

        [Fact]
        public void DropInMetadataPrecedesSaveAndGameplayCannotRaceSnapshot()
        {
            var session = new SessionState { Role = SessionRole.Client, HostPeerId = 3, Phase = ConnectionPhase.Handshaking };
            Assert.True(SessionPackets.Accept(session, 3, PacketType.HandshakeAccept));
            session.AddOrUpdateRemote(new RemotePlayerInfo { PeerId = 3 });
            session.Phase = ConnectionPhase.TransferringSnapshot;
            Assert.True(SessionPackets.Accept(session, 3, PacketType.CrusadeDropInInfo));
            Assert.True(SessionPackets.Accept(session, 3, PacketType.SaveSnapshotChunk));
            Assert.False(SessionPackets.Accept(session, 3, PacketType.WeaponSync));
            session.Phase = ConnectionPhase.InGame;
            Assert.False(SessionPackets.Accept(session, 3, PacketType.SaveSnapshotBegin));
            Assert.True(SessionPackets.Accept(session, 3, PacketType.WeaponSync));
            session.Reset();
            Assert.False(SessionPackets.Accept(session, 3, PacketType.WeaponSync));
        }

        [Fact]
        public void LargeCultSnapshotUsesFragmentableDelivery()
        {
            var w = new NetWriter(PacketType.FollowerBatchSync);
            for (int id = 0; id < 35; id++) new FollowerSyncEntry { FollowerId = id, AnimName = "walk" }.WriteTo(w);
            Assert.Equal(DeliveryMode.ReliableOrdered, SessionPackets.Delivery(DeliveryMode.UnreliableSequenced, w.Length));
            Assert.Equal(DeliveryMode.UnreliableSequenced, SessionPackets.Delivery(DeliveryMode.UnreliableSequenced, 80));
        }
    }
}
