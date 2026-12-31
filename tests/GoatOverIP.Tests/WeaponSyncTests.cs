using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class WeaponSyncTests
    {
        private const byte Host = ProtocolConstants.HostPlayerId;
        private const byte Client = ProtocolConstants.FirstClientPlayerId;
        private const int Sword = 0;
        private const int Axe = 100;
        private const int Fireball = 800;

        private static readonly WeaponRoomScope Room = new WeaponRoomScope(new WeaponRunScope(8, 1234, 1), 0, 0);

        private static WeaponOffer Offer(int id, int item, WeaponOfferKind kind = WeaponOfferKind.Weapon) => new WeaponOffer
        {
            Id = id,
            Path = "Podiums/Weapon",
            Kind = kind,
            Item = item,
            Level = 3,
            TakenBy = WeaponOffer.NotTaken
        };

        private static WeaponClaim Claim(int target, int item, WeaponClaimAction action = WeaponClaimAction.TakeOffer) => new WeaponClaim
        {
            ClaimId = 7,
            Scope = Room,
            TargetId = target,
            Action = action,
            Item = item,
            Level = 3
        };

        private static WeaponClaimOutcome ClientClaims(WeaponOfferBook book, WeaponClaim claim) =>
            book.Claim(claim, Room, Client, playerIsLamb: false).Outcome;

        [Fact]
        public void OfferGoesToOnlyOnePlayer_AndTheOtherPodiumStaysOpen()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            book.Observe(Offer(1, Axe));
            book.Observe(Offer(2, Sword));

            Assert.True(book.MarkTaken(1, Host));
            Assert.Equal(WeaponClaimOutcome.AlreadyTaken, ClientClaims(book, Claim(1, Axe)));
            Assert.Equal(WeaponClaimOutcome.Granted, ClientClaims(book, Claim(2, Sword)));

            // The host pressing the same podium a moment later must not take it over.
            Assert.False(book.MarkTaken(2, Host));
            Assert.True(book.TryGetOffer(2, out WeaponOffer taken));
            Assert.Equal(Client, taken.TakenBy);
        }

        [Fact]
        public void ReadingThePodiumAgain_KeepsItsTaker()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            book.Observe(Offer(1, Axe));
            book.MarkTaken(1, Client);

            // The native podium still reads as free until its pick-up routine finishes.
            Assert.False(book.Observe(Offer(1, Axe)));
            Assert.Equal(WeaponClaimOutcome.AlreadyTaken, ClientClaims(book, Claim(1, Axe)));
        }

        [Fact]
        public void ClaimIsRefused_WhenRerolledFromAnotherRoomOrReservedForTheLamb()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            book.Observe(Offer(1, Axe));
            Assert.True(book.Observe(Offer(1, Sword)));
            Assert.Equal(WeaponClaimOutcome.StaleOffer, ClientClaims(book, Claim(1, Axe)));

            WeaponClaim lastFloor = Claim(1, Sword);
            lastFloor.Scope.Run.Floor = 2;
            Assert.Equal(WeaponClaimOutcome.OutOfScope, ClientClaims(book, lastFloor));

            WeaponOffer lambOnly = Offer(2, Sword);
            lambOnly.LambOnly = true;
            book.Observe(lambOnly);
            Assert.Equal(WeaponClaimOutcome.WrongPlayer, ClientClaims(book, Claim(2, Sword)));

            // None of the refusals may use up the offer.
            Assert.Equal(WeaponClaimOutcome.Granted, ClientClaims(book, Claim(1, Sword)));
        }

        [Fact]
        public void NativeRefusal_ReopensTheOffer()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            book.Observe(Offer(1, Axe));
            Assert.Equal(WeaponClaimOutcome.Granted, ClientClaims(book, Claim(1, Axe)));
            book.Release(1);
            Assert.True(book.MarkTaken(1, Host));
        }

        [Fact]
        public void Reroll_NeedsAnAvailableReroll_AndLeavesTheOfferUntaken()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            WeaponOffer offer = Offer(1, Axe);
            book.Observe(offer);
            Assert.Equal(WeaponClaimOutcome.NotAllowed, ClientClaims(book, Claim(1, Axe, WeaponClaimAction.RerollOffer)));

            offer.CanReroll = true;
            book.Observe(offer);
            Assert.Equal(WeaponClaimOutcome.Granted, ClientClaims(book, Claim(1, Axe, WeaponClaimAction.RerollOffer)));
            Assert.Equal(WeaponClaimOutcome.Granted, ClientClaims(book, Claim(1, Axe)));
        }

        [Fact]
        public void DroppedWeapon_IsConsumedOnce_AndGrantsWhatTheHostRecorded()
        {
            WeaponOfferBook book = new WeaponOfferBook();
            book.AddDrop(new WeaponDrop { Id = 5, Kind = WeaponOfferKind.Curse, Item = Fireball, Level = 4 });

            WeaponClaimResult first = book.Claim(Claim(5, Axe, WeaponClaimAction.TakeDrop), Room, Client, playerIsLamb: false);
            Assert.Equal(WeaponClaimOutcome.Granted, first.Outcome);
            Assert.Equal(WeaponOfferKind.Curse, first.Kind);
            Assert.Equal(Fireball, first.Item);
            Assert.Equal(4, first.Level);

            Assert.Equal(WeaponClaimOutcome.AlreadyTaken, ClientClaims(book, Claim(5, Fireball, WeaponClaimAction.RecycleDrop)));
        }

        [Fact]
        public void OfferBindsToTheNearestFreePodiumWithTheSamePath()
        {
            WeaponOffer offer = Offer(1, Axe);
            offer.X = 4f;
            List<WeaponOffer> podiums = new List<WeaponOffer>
            {
                new WeaponOffer { Path = "Podiums/Curse", X = 4f },
                new WeaponOffer { Path = "Podiums/Weapon", X = 6f },
                new WeaponOffer { Path = "Podiums/Weapon", X = 5f },
                new WeaponOffer { Path = null, X = 4f }
            };
            Assert.Equal(2, WeaponRules.MatchOffer(offer, podiums));

            // A same-named podium elsewhere in the room is a different podium.
            offer.X = 20f;
            Assert.Equal(-1, WeaponRules.MatchOffer(offer, podiums));
        }

        [Fact]
        public void CatchUp_WaitsForTheOpeningChoice_AndNeverInventsAWeapon()
        {
            WeaponLoadout unarmed = new WeaponLoadout { Weapon = WeaponLoadout.NoEquipment, Curse = WeaponLoadout.NoEquipment };
            WeaponLoadout lamb = new WeaponLoadout { Weapon = Axe, WeaponLevel = 3, Curse = Fireball, CurseLevel = 2 };
            const double settled = WeaponRules.CatchUpDelaySeconds;

            // Still choosing, or in the middle of a pick-up animation.
            Assert.False(WeaponRules.TryGetCatchUp(lamb, unarmed, true, true, settled, out _));
            Assert.False(WeaponRules.TryGetCatchUp(lamb, unarmed, false, false, settled - 1.0, out _));

            // Lamb has nothing to copy: no starter sword appears.
            Assert.False(WeaponRules.TryGetCatchUp(unarmed, unarmed, false, false, settled, out _));
            // Whoever just joined is not in the middle of a pick, but may still have one to make.
            Assert.True(WeaponRules.TryGetCatchUp(lamb, unarmed, false, false, WeaponRules.ArrivalCatchUpDelaySeconds, out _, justArrived: true));
            Assert.False(WeaponRules.TryGetCatchUp(lamb, unarmed, false, false, WeaponRules.ArrivalCatchUpDelaySeconds - 0.5, out _, justArrived: true));
            Assert.False(WeaponRules.TryGetCatchUp(lamb, unarmed, true, true, settled, out _, justArrived: true));

            // Only the slot that can no longer be chosen is copied.
            Assert.True(WeaponRules.TryGetCatchUp(lamb, unarmed, false, true, settled, out WeaponLoadout gear));
            Assert.Equal(Axe, gear.Weapon);
            Assert.Equal(3, gear.WeaponLevel);
            Assert.Equal(WeaponLoadout.NoEquipment, gear.Curse);

            Assert.False(WeaponRules.TryGetCatchUp(lamb, lamb, false, false, settled, out _));
        }

        [Fact]
        public void RoomState_SurvivesTheWire()
        {
            WeaponRoomState state = new WeaponRoomState { Scope = Room, RunWeaponLevel = 5, RunCurseLevel = 6 };
            WeaponOffer offer = Offer(9, Fireball, WeaponOfferKind.Curse);
            offer.X = 1.5f;
            offer.Y = -2f;
            offer.Status = WeaponOfferStatus.Spent;
            offer.TakenBy = Client;
            offer.GoatOnly = true;
            offer.CanReroll = true;
            state.Offers.Add(offer);
            state.Drops.Add(new WeaponDrop { Id = 3, ClientToken = 44, Kind = WeaponOfferKind.Weapon, Item = Axe, Level = 2, X = 7f, Y = 8f, Speed = 4.5f, Angle = 270f });

            NetReader r = new NetReader(state.Serialize());
            Assert.Equal(PacketType.WeaponSync, r.ReadPacketType());
            Assert.Equal((byte)WeaponMessage.State, r.ReadByte());
            WeaponRoomState read = WeaponRoomState.ReadFrom(r);

            Assert.False(r.HasMore);
            Assert.Equal(Room, read.Scope);
            Assert.Equal(5, read.RunWeaponLevel);
            Assert.Equal(6, read.RunCurseLevel);
            Assert.Equal(offer, Assert.Single(read.Offers));
            Assert.Equal(state.Drops[0], Assert.Single(read.Drops));
        }

        [Fact]
        public void ClaimResultAndLoadout_SurviveTheWire()
        {
            WeaponClaim claim = Claim(9, Axe, WeaponClaimAction.RecycleDrop);
            NetReader c = new NetReader(claim.Serialize());
            c.ReadPacketType();
            Assert.Equal((byte)WeaponMessage.Claim, c.ReadByte());
            Assert.Equal(claim, WeaponClaim.ReadFrom(c));
            Assert.False(c.HasMore);

            WeaponClaimResult result = new WeaponClaimResult
            {
                ClaimId = 7,
                TargetId = 9,
                Action = WeaponClaimAction.TakeDrop,
                Outcome = WeaponClaimOutcome.Granted,
                Kind = WeaponOfferKind.Weapon,
                Item = Axe,
                Level = 4
            };
            NetReader a = new NetReader(result.Serialize());
            a.ReadPacketType();
            Assert.Equal((byte)WeaponMessage.ClaimResult, a.ReadByte());
            Assert.Equal(result, WeaponClaimResult.ReadFrom(a));
            Assert.False(a.HasMore);

            WeaponLoadout loadout = new WeaponLoadout { Weapon = Axe, WeaponLevel = 3, Curse = Fireball, CurseLevel = 2, Relic = 12, RelicCharged = true };
            NetReader l = new NetReader(WeaponPackets.BuildLoadout(Room.Run, loadout, wantsReply: true));
            l.ReadPacketType();
            Assert.Equal((byte)WeaponMessage.Loadout, l.ReadByte());
            Assert.Equal(Room.Run, WeaponRunScope.ReadFrom(l));
            Assert.Equal(loadout, WeaponLoadout.ReadFrom(l));
            Assert.True(l.ReadBool());
            Assert.False(l.HasMore);
        }

        [Fact]
        public void OnlyTheHostDecidesOffers()
        {
            Assert.False(WeaponPackets.IsForRole(WeaponMessage.State, receiverIsHost: true));
            Assert.False(WeaponPackets.IsForRole(WeaponMessage.ClaimResult, receiverIsHost: true));
            Assert.False(WeaponPackets.IsForRole(WeaponMessage.CatchUp, receiverIsHost: true));
            Assert.False(WeaponPackets.IsForRole(WeaponMessage.Claim, receiverIsHost: false));
            Assert.True(WeaponPackets.IsForRole(WeaponMessage.Claim, receiverIsHost: true));
            Assert.True(WeaponPackets.IsForRole(WeaponMessage.Loadout, receiverIsHost: false));
        }

        [Fact]
        public void CorruptOfferKind_IsRejected()
        {
            WeaponOffer offer = Offer(1, Axe);
            offer.Kind = (WeaponOfferKind)200;
            NetWriter w = new NetWriter();
            offer.WriteTo(w);
            Assert.Throws<InvalidDataException>(() => WeaponOffer.ReadFrom(new NetReader(w.ToArray())));
        }
    }
}
