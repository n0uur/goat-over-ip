using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class FollowerSyncTests
    {
        private const byte Host = ProtocolConstants.HostPlayerId;
        private const byte Client = ProtocolConstants.FirstClientPlayerId;
        private const int Ann = 11;
        private const int Bob = 12;

        private static NewcomerBook Waiting(params int[] ids)
        {
            var book = new NewcomerBook();
            book.Observe(ids);
            return book;
        }

        private static byte OwnerOf(NewcomerBook book, int id) => book.Snapshot().Find(state => state.Id == id).Owner;

        private static NetReader Reader(byte[] packet, out FollowerMessage message)
        {
            var r = new NetReader(packet);
            Assert.Equal(PacketType.FollowerSync, r.ReadPacketType());
            message = (FollowerMessage)r.ReadByte();
            return r;
        }

        [Theory]
        [InlineData(Host, Client)]
        [InlineData(Client, Host)]
        public void SameNewcomer_GoesToWhoeverAsksFirst(byte first, byte second)
        {
            NewcomerBook book = Waiting(Ann);

            Assert.Equal(NewcomerOutcome.Granted, book.Claim(Ann, first));
            Assert.Equal(NewcomerOutcome.Busy, book.Claim(Ann, second));

            Assert.False(book.Commit(Ann, second));
            Assert.Equal(first, OwnerOf(book, Ann));
            Assert.True(book.Commit(Ann, first));
        }

        [Fact]
        public void TwoNewcomers_AreWelcomedAtTheSameTime()
        {
            NewcomerBook book = Waiting(Ann, Bob);

            Assert.Equal(NewcomerOutcome.Granted, book.Claim(Ann, Host));
            Assert.Equal(NewcomerOutcome.Granted, book.Claim(Bob, Client));

            Assert.True(book.Commit(Bob, Client));
            book.Observe(new[] { Ann });
            Assert.Equal(Host, OwnerOf(book, Ann));
            Assert.True(book.Commit(Ann, Host));
            Assert.Empty(book.Snapshot());
        }

        [Fact]
        public void CancelledWelcome_LetsTheOtherPlayerTakeOver()
        {
            NewcomerBook book = Waiting(Ann);
            book.Claim(Ann, Client);

            Assert.True(book.Release(Ann, Client));

            Assert.False(book.Commit(Ann, Client));
            Assert.Equal(NewcomerOutcome.Granted, book.Claim(Ann, Host));
        }

        [Fact]
        public void Release_FromTheOtherPlayer_ChangesNothing()
        {
            NewcomerBook book = Waiting(Ann);
            book.Claim(Ann, Host);

            Assert.False(book.Release(Ann, Client));

            Assert.Equal(Host, OwnerOf(book, Ann));
        }

        [Fact]
        public void DisconnectDuringTheMenu_ReturnsOnlyThatPlayersNewcomers()
        {
            NewcomerBook book = Waiting(Ann, Bob);
            book.Claim(Ann, Client);
            book.Finish(Ann, Client);
            book.Claim(Bob, Host);

            Assert.Equal(new[] { Ann }, book.ReleaseAll(Client));

            Assert.Equal(new[]
            {
                new NewcomerState { Id = Ann, Owner = NewcomerState.Free },
                new NewcomerState { Id = Bob, Owner = Host }
            }, book.Snapshot());
            Assert.False(book.Commit(Ann, Client));
        }

        [Fact]
        public void DuplicateCommit_JoinsOnce()
        {
            NewcomerBook book = Waiting(Ann);
            book.Claim(Ann, Client);

            Assert.True(book.Commit(Ann, Client));
            Assert.False(book.Commit(Ann, Client));
        }

        [Fact]
        public void LateClaimAfterCommit_IsRefused_WhileTheListStillNamesThem()
        {
            NewcomerBook book = Waiting(Ann);
            book.Claim(Ann, Host);
            book.Commit(Ann, Host);
            book.Observe(new[] { Ann });

            Assert.Equal(NewcomerOutcome.Gone, book.Claim(Ann, Client));
            Assert.Empty(book.Snapshot());

            book.Observe(new int[0]);
            Assert.Equal(NewcomerOutcome.Gone, book.Claim(Ann, Client));
        }

        [Fact]
        public void FollowerWhoQueuesAgain_CanBeWelcomedAgain()
        {
            NewcomerBook book = Waiting(Ann);
            book.Claim(Ann, Host);
            book.Commit(Ann, Host);
            book.Observe(new int[0]);

            book.Observe(new[] { Ann });

            Assert.Equal(NewcomerOutcome.Granted, book.Claim(Ann, Client));
        }

        [Fact]
        public void HeldFollower_IgnoresTheOtherPlayer_UntilEverythingIsReleased()
        {
            var leases = new FollowerLeases();
            Assert.True(leases.Acquire(Ann, Client, FollowerLease.Talk));
            Assert.True(leases.Acquire(Ann, Client, FollowerLease.Hold));

            Assert.True(leases.Blocks(Ann, Host));
            Assert.False(leases.Acquire(Ann, Host, FollowerLease.Talk));
            Assert.False(leases.Release(Ann, Host, FollowerLease.Talk));

            Assert.False(leases.Release(Ann, Client, FollowerLease.Hold));
            Assert.True(leases.Contains(Ann));
            Assert.True(leases.Release(Ann, Client, FollowerLease.Talk));
            Assert.True(leases.Acquire(Ann, Host, FollowerLease.Talk));
        }

        [Fact]
        public void Disconnect_FreesOnlyTheFollowersOfThatPlayer()
        {
            var leases = new FollowerLeases();
            leases.Acquire(Ann, Client, FollowerLease.Hold);
            leases.Acquire(Bob, Host, FollowerLease.Talk);

            Assert.Equal(new[] { Ann }, leases.ReleaseAll(Client));

            Assert.False(leases.Contains(Ann));
            Assert.True(leases.Has(Bob, Host, FollowerLease.Talk));
        }

        [Fact]
        public void Orders_ArriveInSequenceWithTheirDetails()
        {
            var orders = new List<FollowerOrder>
            {
                new FollowerOrder { Kind = FollowerOrderKind.Hold, FollowerId = Ann },
                new FollowerOrder
                {
                    Kind = FollowerOrderKind.Assign, FollowerId = Ann, EndsHold = true, Task = "FollowerTask_Sleep", TaskType = 5,
                    StructureId = 40, OtherId = Bob, Number = -1, Text = "term", FlagB = true, HasPosition = true, X = 1f, Y = -2f, Z = 0.5f
                },
                new FollowerOrder { Kind = FollowerOrderKind.TalkEnd, FollowerId = Bob }
            };

            NetReader r = Reader(FollowerPackets.List(FollowerMessage.Orders, orders, (order, w) => order.Write(w)), out FollowerMessage message);

            Assert.Equal(FollowerMessage.Orders, message);
            Assert.Equal(orders, FollowerPackets.ReadList(r, FollowerOrder.ReadFrom));
            Assert.Equal(0, r.Remaining);
        }

        [Fact]
        public void Views_ArriveUnchanged()
        {
            var views = new List<FollowerView>
            {
                new FollowerView { FollowerId = Ann, Task = string.Empty, Text = string.Empty, Flags = FollowerViewFlags.InteractionEnabled },
                new FollowerView
                {
                    FollowerId = Bob, Task = "FollowerTask_FightFollower", State = 3, StructureId = 7, OtherId = Ann, Number = 2, Text = "x",
                    Flags = FollowerViewFlags.Fighting | FollowerViewFlags.LightningIncoming
                }
            };

            NetReader r = Reader(FollowerPackets.List(FollowerMessage.Views, views, (view, w) => view.Write(w)), out _);

            Assert.Equal(views, FollowerPackets.ReadList(r, FollowerView.ReadFrom));
            Assert.Equal(0, r.Remaining);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(3)]
        [InlineData(int.MaxValue)]
        public void ListWithImpossibleCount_IsRejected(int count)
        {
            var w = new NetWriter();
            w.WriteInt32(count);
            w.WriteByte(0);

            Assert.Throws<InvalidDataException>(() => FollowerPackets.ReadList(new NetReader(w.ToArray()), FollowerPose.ReadFrom));
        }

        [Theory]
        [InlineData(FollowerMessage.Commit, true)]
        [InlineData(FollowerMessage.Orders, true)]
        [InlineData(FollowerMessage.Newcomers, false)]
        [InlineData(FollowerMessage.Views, false)]
        public void Messages_AreOnlyAcceptedByTheirReceiver(FollowerMessage message, bool forHost)
        {
            Assert.Equal(forHost, FollowerPackets.IsForRole(message, isHost: true));
            Assert.Equal(!forHost, FollowerPackets.IsForRole(message, isHost: false));
        }
    }
}
