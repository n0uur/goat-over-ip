using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public class InteractionFocusTests
    {
        private static readonly InteractionFocus Follower = new(1, 0, 0, 0, "Follower", FocusKind.Follower, 108);
        private static readonly InteractionFocus Kitchen = new(1, 0, 0, 0, "Kitchen", FocusKind.Structure, 108);
        private readonly InteractionFocusSync host = new();
        private readonly InteractionFocusSync client = new();

        private static void Deliver(byte[] packet, InteractionFocusSync destination, bool toHost)
        {
            var r = new NetReader(packet);
            Assert.Equal(PacketType.InteractionFocus, r.ReadPacketType());
            destination.Receive(toHost, r);
        }

        private void Exchange()
        {
            Deliver(client.Snapshot(), host, true);
            Deliver(host.Snapshot(), client, false);
        }

        [Fact]
        public void SimultaneousExclusiveTargetDoesNotDispatchTwice()
        {
            host.Select(true, Follower);
            client.Select(false, Follower);
            Assert.False(client.CanUse);
            Exchange();
            Assert.True(host.CanUse);
            Assert.True(host.Remote.Empty);
            Assert.False(client.CanUse);
            Assert.True(client.Remote.IsFollower(108));
            host.Select(true, default);
            Deliver(host.Snapshot(), client, false);
            Assert.False(client.CanUse); // a release isn't a grant for the denied request
        }

        [Fact]
        public void ClientFirstWinsUntilNativeReleaseAndCanUseIndependentObject()
        {
            client.Select(false, Kitchen);
            Exchange();
            Assert.True(client.CanUse);
            host.Select(true, Kitchen);
            Assert.False(host.CanUse);
            host.Select(true, Follower);
            Assert.True(host.CanUse);
            Assert.True(host.Remote.IsStructure(1, 108));
            Assert.False(host.Remote.IsStructure(2, 108));
            client.Select(false, Kitchen, holding: true);
            Exchange();
            Assert.True(host.RemoteHolding);
            client.Select(false, default);
            Exchange();
            Assert.False(host.RemoteHolding);
            host.Select(true, Kitchen);
            Assert.True(host.CanUse);
        }

        [Fact]
        public void InFlightApprovalCannotFollowTargetSwitchOrDisconnect()
        {
            client.Select(false, Follower);
            Deliver(client.Snapshot(), host, true);
            var delayed = host.Snapshot();
            client.Select(false, Kitchen);
            Deliver(delayed, client, false);
            Assert.False(client.CanUse);
            Exchange();
            Assert.True(client.CanUse);
            client.Reset();
            host.Reset();
            Assert.False(client.CanUse);
            Assert.True(host.Remote.Empty);
        }

        [Fact]
        public void IdenticalPodiumCoordinatesInAnotherRoomAreIndependent()
        {
            host.Select(true, new(10, 23, 1, 0, "Podium", FocusKind.World, 0, 10, 20));
            client.Select(false, new(10, 23, 1, 1, "Podium", FocusKind.World, 0, 10, 20));
            Exchange();
            Assert.True(host.CanUse && client.CanUse);
        }
    }
}
