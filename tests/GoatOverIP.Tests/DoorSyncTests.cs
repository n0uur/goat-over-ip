using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class DoorSyncTests
    {
        [Fact]
        public void ReturnToSameCoordinatesDoesNotAuthorizeAnOldExitRequest()
        {
            RoomPosition room = new RoomPosition(8, 317, 2, 1, 0, -1);
            RoomVisit firstVisit = new RoomVisit(11, room);
            RoomExit north = new RoomExit(0, 3, 0, 0);
            NetReader wire = new NetReader(CombatPacketBuilder.BuildRoomTransitionReady(firstVisit, north, true));
            Assert.Equal(PacketType.RoomTransitionReady, wire.ReadPacketType());
            RoomVisit requestVisit = RoomVisit.ReadFrom(wire);
            RoomExit requestedDoor = RoomExit.ReadFrom(wire);
            Assert.True(wire.ReadBool());

            Assert.True(firstVisit.Matches(requestVisit));
            Assert.False(new RoomVisit(13, room).Matches(requestVisit));
            Assert.False(new RoomVisit(11, new RoomPosition(8, 317, 2, 2, 0, -1)).Matches(requestVisit));
            Assert.False(new RoomVisit(11, new RoomPosition(8, 318, 2, 1, 0, -1)).Matches(requestVisit));
            Assert.True(north.Matches(requestedDoor));
            Assert.False(new RoomExit(0, 4, 0, 0).Matches(requestedDoor));
        }

        [Theory]
        [InlineData(false, false, true, false, false)]
        [InlineData(false, false, true, true, true)]
        [InlineData(true, false, false, true, false)]
        [InlineData(false, true, false, true, false)]
        [InlineData(false, false, false, false, true)]
        public void OnlyTheRequestedDoorsNativeLockDeterminesTraversal(bool hidden, bool forced, bool active, bool open, bool allowed)
        {
            Assert.Equal(allowed, RoomExitPolicy.LocksPermitTraversal(hidden, forced, active, open));
        }

        [Fact]
        public void RealCompletionReplaysOnceAndDoesNotOpenDoorsTheHostLeftClosed()
        {
            RoomPosition room = new RoomPosition(8, 317, 2, 1, 0, -1);
            RoomVisit visit = new RoomVisit(12, room);
            RoomDoorState before = new RoomDoorState { Visit = visit, Active = 0b0011, Forced = 0b0010 };
            RoomDoorState hostCompletion = before;
            hostCompletion.RoomCompleted = true;
            hostCompletion.HasCompletionEvent = true;
            hostCompletion.WasCombatRoom = true;
            hostCompletion.DoorsDown = false;
            hostCompletion.Completed = 0b0001;

            NetReader wire = new NetReader(hostCompletion.Serialize());
            Assert.Equal(PacketType.DoorSync, wire.ReadPacketType());
            Assert.Equal(DoorSyncKind.RoomState, (DoorSyncKind)wire.ReadByte());
            RoomDoorState received = RoomDoorState.ReadFrom(wire);
            Assert.True(received.ShouldReplayCompletion(visit, before));
            Assert.True(received.WasCombatRoom);
            Assert.False(received.DoorsDown);
            Assert.Equal(0b0010, received.Forced);
            Assert.Equal(0b0001, received.Completed);
            Assert.False(received.DoorsOpen);
            Assert.False(received.ShouldReplayCompletion(visit, received));
            Assert.False(received.ShouldReplayCompletion(new RoomVisit(13, room), before));
            Assert.False(received.ShouldReplayCompletion(default, default));

            RoomDoorState catchUp = received;
            catchUp.HasCompletionEvent = false;
            Assert.False(catchUp.ShouldReplayCompletion(visit, before));
            RoomDoorState openedWithoutCompleting = before;
            openedWithoutCompleting.Open = 0b0001;
            openedWithoutCompleting.DoorsOpen = true;
            Assert.False(openedWithoutCompleting.ShouldReplayCompletion(visit, before));
        }

        [Fact]
        public void CancelFromAnotherExitCannotCancelTheCurrentDoor()
        {
            CrusadeCoordinator coordinator = new CrusadeCoordinator();
            coordinator.SetPlayerReadyForRoom(0, "Lamb", 1, 0, true, 2, 0, out _);
            coordinator.SetPlayerReadyForRoom(0, "Lamb", 0, 1, true, 2, 1, out _);

            Assert.Equal(RoomTransitionOutcome.None,
                coordinator.SetPlayerReadyForRoom(0, "Lamb", 1, 0, false, 2, 2, out _));
            Assert.Equal(RoomTransitionOutcome.CommitNow,
                coordinator.SetPlayerReadyForRoom(1, "Goat", 0, 1, true, 2, 2.1, out _));
        }
    }
}
