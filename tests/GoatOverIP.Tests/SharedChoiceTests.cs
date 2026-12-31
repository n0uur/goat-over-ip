using System.IO;
using GoatOverIP.Core.Net;
using Xunit;

namespace GoatOverIP.Tests
{
    public class SharedChoiceTests
    {
        private static SharedChoiceMessage RoundTrip(SharedChoiceMessage message)
        {
            NetReader r = new NetReader(message.Serialize());
            Assert.Equal(PacketType.SharedChoice, r.ReadPacketType());
            SharedChoiceMessage read = SharedChoiceMessage.ReadFrom(r);
            Assert.False(r.HasMore);
            return read;
        }

        [Fact]
        public void OpenCarriesBothCardsAndTheRoom()
        {
            WeaponRoomScope scope = new WeaponRoomScope(new WeaponRunScope(7, 1234, 2), -1, 3);
            SharedChoiceMessage read = RoundTrip(new SharedChoiceMessage
            {
                Kind = SharedChoiceKind.Open, Id = 41, Index = SharedChoiceMessage.NoCard, Scope = scope,
                First = new LootCard(5, 1), Second = new LootCard(9, 0)
            });
            Assert.Equal(41, read.Id);
            Assert.Equal(SharedChoiceMessage.NoCard, read.Index);
            Assert.Equal(scope, read.Scope);
            Assert.Equal(new LootCard(5, 1), read.First);
            Assert.Equal(new LootCard(9, 0), read.Second);
        }

        [Theory]
        [InlineData(SharedChoiceKind.Highlight, 0)]
        [InlineData(SharedChoiceKind.Ask, 1)]
        [InlineData(SharedChoiceKind.Close, 1)]
        [InlineData(SharedChoiceKind.Close, SharedChoiceMessage.NoCard)]
        public void IndexSurvives(SharedChoiceKind kind, int index)
        {
            SharedChoiceMessage read = RoundTrip(new SharedChoiceMessage { Kind = kind, Id = 3, Index = index });
            Assert.Equal(kind, read.Kind);
            Assert.Equal(3, read.Id);
            Assert.Equal(index, read.Index);
        }

        [Fact]
        public void LookCarriesWhatThePromptShows()
        {
            GearLook gear = RoundTrip(new SharedChoiceMessage
            {
                Kind = SharedChoiceKind.Look,
                Gear = new GearLook { Item = 12, Level = 4, Damage = 2.5f, Speed = 0.8f }
            }).Gear;
            Assert.False(gear.Relic);
            Assert.Equal(12, gear.Item);
            Assert.Equal(4, gear.Level);
            Assert.Equal(2.5f, gear.Damage);
            Assert.Equal(0.8f, gear.Speed);
            Assert.Equal(SharedChoiceKind.LookAway, RoundTrip(new SharedChoiceMessage { Kind = SharedChoiceKind.LookAway }).Kind);
        }

        [Fact]
        public void RejectsUnknownKindsAndCards()
        {
            Assert.Throws<InvalidDataException>(() => SharedChoiceMessage.ReadFrom(new NetReader(new byte[] { 99 })));
            Assert.Throws<InvalidDataException>(() =>
                SharedChoiceMessage.ReadFrom(new NetReader(new byte[] { (byte)SharedChoiceKind.Ask, 1, 0, 0, 0, 7 })));
        }
    }
}
