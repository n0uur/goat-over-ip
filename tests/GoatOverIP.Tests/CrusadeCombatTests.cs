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

            PendingCrusadeProposal prop = cc.CreateProposal(0, "Lamb", location: 8, sceneName: "Dungeon1", nowSeconds: 100.0);
            Assert.NotNull(cc.ActiveProposal);
            Assert.Equal("Lamb", prop.ProposerName);
            Assert.False(cc.CheckProposalExpired(120.0));

            // Wrong ID ignored
            Assert.Equal(CrusadeProposalOutcome.Ignored, cc.HandleProposalResponse(999, accepted: true));
            Assert.NotNull(cc.ActiveProposal);

            // Accept clears proposal
            Assert.Equal(CrusadeProposalOutcome.Accepted, cc.HandleProposalResponse(prop.ProposalId, accepted: true));
            Assert.Null(cc.ActiveProposal);

            // Decline
            PendingCrusadeProposal prop2 = cc.CreateProposal(1, "Goat", location: 12, sceneName: "Dungeon2", nowSeconds: 200.0);
            Assert.Equal(CrusadeProposalOutcome.Declined, cc.HandleProposalResponse(prop2.ProposalId, accepted: false));
            Assert.Null(cc.ActiveProposal);

            // Expiry after 30s
            cc.CreateProposal(0, "Lamb", location: 8, sceneName: "Dungeon1", nowSeconds: 300.0);
            Assert.True(cc.CheckProposalExpired(331.0));
            Assert.Null(cc.ActiveProposal);
        }

        [Fact]
        public void CrusadeCoordinator_RoomTransition_InstantWhenBothReady_Or3sCancellableCountdown()
        {
            CrusadeCoordinator cc = new CrusadeCoordinator();

            // 1 player touches North door (0, 1) -> starts 3s countdown
            RoomTransitionOutcome o1 = cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2, nowSeconds: 10.0, out float rem1);
            Assert.Equal(RoomTransitionOutcome.CountdownUpdated, o1);
            Assert.True(cc.RoomCountdownActive);
            Assert.InRange(rem1, 2.9f, 3.1f);

            // Stepping back cancels countdown cleanly
            RoomTransitionOutcome oCancel = cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: false, totalPlayers: 2, nowSeconds: 11.0, out _);
            Assert.Equal(RoomTransitionOutcome.Cancelled, oCancel);
            Assert.False(cc.RoomCountdownActive);

            // Re-enter door, wait 3s -> commits automatically
            cc.SetPlayerReadyForRoom(0, "Lamb", 0, 1, ready: true, totalPlayers: 2, nowSeconds: 20.0, out _);
            Assert.Equal(RoomTransitionOutcome.CountdownUpdated, cc.TickRoomCountdown(21.5, out float midRem));
            Assert.InRange(midRem, 1.4f, 1.6f);
            Assert.Equal(RoomTransitionOutcome.CommitNow, cc.TickRoomCountdown(23.1, out _));
            Assert.False(cc.RoomCountdownActive);

            // Both players touch door -> commits immediately without waiting 3s!
            cc.SetPlayerReadyForRoom(0, "Lamb", 1, 0, ready: true, totalPlayers: 2, nowSeconds: 30.0, out _);
            RoomTransitionOutcome oBoth = cc.SetPlayerReadyForRoom(1, "Goat", 1, 0, ready: true, totalPlayers: 2, nowSeconds: 30.2, out _);
            Assert.Equal(RoomTransitionOutcome.CommitNow, oBoth);
            Assert.False(cc.RoomCountdownActive);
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
        public void TempleCoordinator_ProposalAcceptDeclineAndExpiry()
        {
            TempleCoordinator tc = new TempleCoordinator();
            PendingTempleProposal prop = tc.CreateProposal(0, "Lamb", nowSeconds: 50.0);
            Assert.NotNull(tc.ActiveProposal);
            Assert.Equal("Lamb", prop.ProposerName);
            Assert.False(tc.CheckExpired(70.0));

            Assert.Equal(CrusadeProposalOutcome.Ignored, tc.HandleResponse(999, accepted: true));
            Assert.Equal(CrusadeProposalOutcome.Accepted, tc.HandleResponse(prop.ProposalId, accepted: true));
            Assert.Null(tc.ActiveProposal);

            PendingTempleProposal prop2 = tc.CreateProposal(1, "Goat", nowSeconds: 100.0);
            Assert.Equal(CrusadeProposalOutcome.Declined, tc.HandleResponse(prop2.ProposalId, accepted: false));

            tc.CreateProposal(0, "Lamb", nowSeconds: 200.0);
            Assert.True(tc.CheckExpired(235.0));
            Assert.Null(tc.ActiveProposal);
        }
    }
}
