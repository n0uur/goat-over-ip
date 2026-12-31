using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class CrusadeCombatTests
    {
        [Fact]
        public void CrusadeCoordinator_ProposalAcceptDeclineAndExpiry()
        {
            CrusadeCoordinator cc = new CrusadeCoordinator();

            PendingCrusadeProposal prop = cc.CreateProposal(0, "Lamb", location: 8, sceneName: "Dungeon1");
            Assert.NotNull(cc.ActiveProposal);
            Assert.Equal("Lamb", prop.ProposerName);

            // Wrong ID ignored
            Assert.Equal(CrusadeProposalOutcome.Ignored, cc.HandleProposalResponse(999, accepted: true));
            Assert.NotNull(cc.ActiveProposal);

            // Accept clears proposal
            Assert.Equal(CrusadeProposalOutcome.Accepted, cc.HandleProposalResponse(prop.ProposalId, accepted: true));
            Assert.Null(cc.ActiveProposal);

            // Decline
            PendingCrusadeProposal prop2 = cc.CreateProposal(1, "Goat", location: 12, sceneName: "Dungeon2");
            Assert.Equal(CrusadeProposalOutcome.Declined, cc.HandleProposalResponse(prop2.ProposalId, accepted: false));
            Assert.Null(cc.ActiveProposal);
        }

        [Fact]
        public void CrusadeCoordinator_RoomTransition_WaitsForEverybody()
        {
            CrusadeCoordinator cc = new CrusadeCoordinator();
            Assert.Equal(RoomTransitionOutcome.Waiting, cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2));
            Assert.Equal(RoomTransitionOutcome.Waiting, cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2));
            Assert.True(cc.RoomWaitActive);
            Assert.Equal(0, cc.RoomInitiatorId);

            // Walking away ends it.
            Assert.Equal(RoomTransitionOutcome.Cancelled, cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: false, totalPlayers: 2));
            Assert.False(cc.RoomWaitActive);

            // So does a partner who never came and says no.
            cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2);
            Assert.Equal(RoomTransitionOutcome.Cancelled, cc.SetPlayerReadyForRoom(1, "Goat", 0, 1, ready: false, totalPlayers: 2));
            Assert.Equal(RoomTransitionOutcome.Waiting, cc.SetPlayerReadyForRoom(1, "Goat", 0, 1, ready: true, totalPlayers: 2));

            Assert.Equal(RoomTransitionOutcome.CommitNow, cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2));
            Assert.False(cc.RoomWaitActive);
        }

        [Fact]
        public void CrusadeCoordinator_DifferentDoorsNeverOpen()
        {
            CrusadeCoordinator cc = new CrusadeCoordinator();
            cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2);
            Assert.Equal(RoomTransitionOutcome.Waiting, cc.SetPlayerReadyForRoom(1, "Goat", 1, 0, ready: true, totalPlayers: 2));
            Assert.Equal(1, cc.RoomInitiatorId);
        }

        [Fact]
        public void CombatValidator_ValidatesRangeDamageRoomAndRate()
        {
            CombatValidator cv = new CombatValidator();

            // Valid melee hit
            Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(1, 23, 23, true, false, 12.5f, 3.2f, false, 10.0, out float dmg));
            Assert.Equal(12.5f, dmg);

            // Room mismatch rejected
            Assert.Equal(HitValidationResult.RoomMismatch, cv.ValidateHitClaim(1, 24, 23, true, false, 5f, 2f, false, 10.1, out _));

            // Dead target rejected
            Assert.Equal(HitValidationResult.TargetMissingOrDead, cv.ValidateHitClaim(1, 23, 23, false, false, 5f, 2f, false, 10.2, out _));

            // A boss that became invulnerable in the meantime takes nothing
            Assert.Equal(HitValidationResult.TargetInvulnerable, cv.ValidateHitClaim(1, 23, 23, true, true, 5f, 2f, false, 10.25, out float none));
            Assert.Equal(0f, none);

            // Between rooms there is nothing to hit
            Assert.Equal(HitValidationResult.RoomMismatch, cv.ValidateHitClaim(1, 0, 0, true, false, 5f, 2f, false, 10.25, out _));

            // Out of melee range rejected, but allowed for ranged/curse
            Assert.Equal(HitValidationResult.OutOfRange, cv.ValidateHitClaim(1, 23, 23, true, false, 5f, 20f, false, 10.3, out _));
            Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(1, 23, 23, true, false, 5f, 20f, true, 10.4, out _));

            // NaN / negative rejected, huge damage clamped
            Assert.Equal(HitValidationResult.InvalidDamage, cv.ValidateHitClaim(1, 23, 23, true, false, -4f, 2f, false, 10.5, out _));
            Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(1, 23, 23, true, false, 9999f, 2f, false, 10.6, out float clamped));
            Assert.Equal(CombatValidator.MaxPlausibleSingleHitDamage, clamped);
            Assert.Equal(HitValidationResult.InvalidDamage, cv.ValidateHitClaim(1, 23, 23, true, false, float.NaN, 0, false, 11, out _));
            for (int i = 0; i < CombatValidator.MaxHitsPerSecondPerPlayer; i++)
                Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(1, 23, 23, true, false, 1, 2, false, 20, out _));
            Assert.Equal(HitValidationResult.RateLimited, cv.ValidateHitClaim(1, 23, 23, true, false, 1, 2, false, 20.5, out _));
            Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(0, 23, 23, true, false, 1, 2, false, 20.5, out _));
            Assert.Equal(HitValidationResult.Valid, cv.ValidateHitClaim(1, 23, 23, true, false, 1, 2, false, 21.1, out _));
        }

        [Fact]
        public void CombatPackets_RoundTrip_CrusadeAndCombat()
        {
            CrusadeStartPacket cs = new CrusadeStartPacket
            {
                Location = 8,
                SceneName = "Dungeon1",
                Seed = 123456789,
                DungeonLayer = 2,
                UseAllLayers = false,
                BossFight = true
            };
            NetReader r1 = new NetReader(cs.Serialize());
            Assert.Equal(PacketType.CrusadeStart, r1.ReadPacketType());
            CrusadeStartPacket csOut = CrusadeStartPacket.Deserialize(r1);
            Assert.Equal(cs.Seed, csOut.Seed);
            Assert.Equal(cs.SceneName, csOut.SceneName);
            Assert.Equal(cs.BossFight, csOut.BossFight);

            PlayerCombatStatePacket pc = new PlayerCombatStatePacket
            {
                PlayerId = 1,
                Hp = 4f,
                TotalHp = 6f,
                BlueHearts = 2f,
                Fervour = 35.5f,
                IsKnockedOut = true,
                Untouchable = true
            };
            NetReader r2 = new NetReader(pc.Serialize());
            Assert.Equal(PacketType.PlayerCombatState, r2.ReadPacketType());
            PlayerCombatStatePacket pcOut = PlayerCombatStatePacket.Deserialize(r2);
            Assert.Equal(pc.Fervour, pcOut.Fervour);
            Assert.Equal(pc, pcOut);

            EnemyHitClaimPacket claim = new EnemyHitClaimPacket { PlayerId = 1, Room = 77, NetEnemyId = 5, Damage = 3.5f, AttackType = 2, AttackFlags = 9, Ranged = true, HitX = 1f, HitY = 2f, HitZ = 3f };
            NetReader r3 = new NetReader(claim.Serialize());
            Assert.Equal(PacketType.EnemyHitClaim, r3.ReadPacketType());
            Assert.Equal(claim, EnemyHitClaimPacket.Deserialize(r3));
            Assert.Equal(0, r3.Remaining);
        }

        [Fact]
        public void TempleCoordinator_NobodyGoesWithoutAnAnswer()
        {
            TempleCoordinator tc = new TempleCoordinator();
            PendingTempleProposal door = tc.CreateProposal(0, "Lamb", atDoor: true);
            Assert.True(door.AtDoor);
            Assert.Equal("Lamb", door.ProposerName);
            Assert.Equal(CrusadeProposalOutcome.Ignored, tc.HandleResponse(999, accepted: true));
            Assert.Equal(CrusadeProposalOutcome.Accepted, tc.HandleResponse(door.ProposalId, accepted: true));
            Assert.Null(tc.ActiveProposal);

            PendingTempleProposal altar = tc.CreateProposal(1, "Goat", atDoor: false);
            Assert.Equal(CrusadeProposalOutcome.Declined, tc.HandleResponse(altar.ProposalId, accepted: false));
            Assert.Null(tc.ActiveProposal);
        }
    }
}
