using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class EncounterSyncTests
    {
        private const uint Room = 11;
        private const byte Lamb = ProtocolConstants.HostPlayerId;
        private const byte Goat = ProtocolConstants.FirstClientPlayerId;

        private static EnemyDescriptor Host(int id, string name, string path, float x) => new EnemyDescriptor { Id = id, Name = name, Path = path, X = x };
        private static LocalEnemy Local(string name, string path, float x) => new LocalEnemy { Name = name, Path = path, X = x };

        private static EnemyLedger InRoom(params int[] ids)
        {
            EnemyLedger ledger = new EnemyLedger();
            ledger.EnterRoom(Room);
            Assert.True(ledger.BeginRoster(Room));
            foreach (int id in ids) Assert.True(ledger.Admit(id));
            return ledger;
        }

        // ---------------- BINDING ----------------

        [Fact]
        public void Binder_SamePlaceWinsOverDistance()
        {
            // The two archers swapped sides on the host. Their place in the room still tells them apart.
            EnemyBinding binding = EnemyBinder.Bind(
                new[] { Host(1, "Archer", "Enemies#0/Archer#0", 5f), Host(2, "Archer", "Enemies#0/Archer#1", 0f) },
                new[] { Local("Archer", "Enemies#0/Archer#0", 0f), Local("Archer", "Enemies#0/Archer#1", 5f) }, 4f);
            Assert.Equal(0, binding.Matches[0]);
            Assert.Equal(1, binding.Matches[1]);
            Assert.Empty(binding.Missing);
            Assert.Empty(binding.Extra);
        }

        [Fact]
        public void Binder_ClosestPairFirst_AndReportsMissingAndExtra()
        {
            EnemyBinding binding = EnemyBinder.Bind(
                new[] { Host(1, "Slime", "a", 0f), Host(2, "Slime", "b", 1f), Host(3, "Bat", "c", 0f), Host(4, "Slime", "d", 50f) },
                new[] { Local("Slime", "x", 1.1f), Local("Slime", "y", -0.5f), Local("Worm", "z", 0f) }, 4f);
            Assert.Equal(1, binding.Matches[0]);
            Assert.Equal(0, binding.Matches[1]);
            Assert.Equal(new[] { 2, 3 }, binding.Missing);
            Assert.Equal(new[] { 2 }, binding.Extra);
        }

        [Fact]
        public void Binder_SamePathWithAnotherPrefabIsNotTheSameEnemy()
        {
            EnemyBinding binding = EnemyBinder.Bind(new[] { Host(1, "Bat", "p", 0f) }, new[] { Local("Slime", "p", 0f) }, 4f);
            Assert.Empty(binding.Matches);
            Assert.Equal(new[] { 0 }, binding.Missing);
            Assert.Equal(new[] { 0 }, binding.Extra);
        }

        // ---------------- SPAWN, HIT, DEATH ORDER ----------------

        [Fact]
        public void Ledger_NothingBeforeTheRosterCounts()
        {
            EnemyLedger ledger = new EnemyLedger();
            ledger.EnterRoom(Room);
            Assert.False(ledger.Accepts(Room));
            Assert.False(ledger.BeginRoster(Room + 1));
            Assert.True(ledger.BeginRoster(Room));
            Assert.True(ledger.Accepts(Room));
            Assert.False(ledger.Accepts(Room + 1));
        }

        [Fact]
        public void Ledger_LeavingTheRoomForgetsItAndRejectsItsLatePackets()
        {
            EnemyLedger ledger = InRoom(1);
            Assert.True(ledger.EnterRoom(Room + 1));
            Assert.False(ledger.Accepts(Room));
            Assert.False(ledger.AcceptsMotion(Room, 5));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(1, 1, true));
            Assert.False(ledger.BeginRoster(Room));
            // Waiting for the new room's own roster.
            Assert.False(ledger.Accepts(Room + 1));
        }

        [Fact]
        public void Ledger_DeathHappensOnce_AndNothingBringsTheEnemyBack()
        {
            EnemyLedger ledger = InRoom(1);
            Assert.Equal(HitDecision.Damage, ledger.Hit(1, 1, false));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(1, 1, false));
            Assert.Equal(HitDecision.Kill, ledger.Hit(1, 3, true));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(1, 3, true));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(1, 4, true));
            Assert.False(ledger.IsAlive(1));
            Assert.True(ledger.BeginRoster(Room));
            Assert.False(ledger.Admit(1));
            // The body is cleaned up by the native death, not taken away.
            Assert.False(ledger.Remove(1));
        }

        [Fact]
        public void Corpse_IsOverdueOnce_AndOnlyAfterTheHostLostItsOwn()
        {
            CorpseWatch corpses = new CorpseWatch(3f);
            corpses.Died(1);
            Assert.Empty(corpses.TakeOverdue(1000f));
            corpses.HostLost(1, 1000f);
            // A repeated message does not extend the wait.
            corpses.HostLost(1, 1002f);
            Assert.Empty(corpses.TakeOverdue(1002.9f));
            Assert.Equal(new[] { 1 }, corpses.TakeOverdue(1003f));
            Assert.Empty(corpses.TakeOverdue(2000f));
        }

        [Fact]
        public void Corpse_ThatWasRaisedOrNeverDied_IsLeftAlone()
        {
            CorpseWatch corpses = new CorpseWatch(3f);
            corpses.Died(1);
            corpses.HostLost(1, 0f);
            corpses.Forget(1);
            corpses.HostLost(2, 0f);
            Assert.Empty(corpses.TakeOverdue(100f));
        }

        [Fact]
        public void Ledger_DespawnIsFinal_EvenBeforeALateSpawn()
        {
            EnemyLedger ledger = InRoom(1);
            Assert.True(ledger.Remove(1));
            Assert.False(ledger.Remove(1));
            Assert.False(ledger.Admit(1));
            Assert.False(ledger.Remove(2));
            Assert.False(ledger.Admit(2));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(1, 9, false));
            Assert.Equal(HitDecision.Ignore, ledger.Hit(99, 9, false));
        }

        [Fact]
        public void Ledger_LostCopyIsBoundAgainByTheNextRoster()
        {
            EnemyLedger ledger = InRoom(1);
            ledger.Forget(1);
            Assert.True(ledger.Admit(1));
        }

        [Fact]
        public void Ledger_OldMotionIsDropped_ButOneBatchMaySpanPackets()
        {
            EnemyLedger ledger = InRoom(1);
            Assert.True(ledger.AcceptsMotion(Room, 7));
            Assert.True(ledger.AcceptsMotion(Room, 7));
            Assert.False(ledger.AcceptsMotion(Room, 6));
            Assert.True(ledger.AcceptsMotion(Room, 8));
        }

        // ---------------- CREDIT, WAVES ----------------

        [Fact]
        public void KillCredit_FirstConfirmedKillStands()
        {
            KillCredits credits = new KillCredits();
            Assert.True(credits.Confirm(4, HitSource.Client));
            Assert.False(credits.Confirm(4, HitSource.Host));
            Assert.Equal(HitSource.Client, credits.KillerOf(4));
            Assert.True(credits.IsDead(4));
            Assert.False(credits.IsDead(5));
            Assert.Equal(HitSource.Nobody, credits.KillerOf(5));
        }

        [Fact]
        public void Rounds_OnlyMoveForward_AndEndOnce()
        {
            RoundProgress rounds = new RoundProgress();
            Assert.True(rounds.Start(1));
            Assert.False(rounds.Start(1));
            // A late joiner starts in the middle.
            Assert.True(rounds.Start(3));
            Assert.False(rounds.Start(2));
            Assert.True(rounds.Complete());
            Assert.False(rounds.Complete());
            Assert.False(rounds.Start(4));
            Assert.Equal(3, rounds.Round);
        }

        // ---------------- KNOCKOUT ----------------

        [Fact]
        public void Knockout_SecondFallEndsTheRunOnce()
        {
            KnockoutArbiter arbiter = new KnockoutArbiter();
            Assert.Equal(FallOutcome.Down, arbiter.Fall(Goat, false));
            Assert.Equal(FallOutcome.Ignored, arbiter.Fall(Goat, false));
            Assert.Equal(FallOutcome.RunOver, arbiter.Fall(Lamb, false));
            Assert.True(arbiter.RunIsOver);
            Assert.Equal(FallOutcome.Ignored, arbiter.Fall(Lamb, false));
            // Neither a revive in flight nor a cleared room undoes it.
            Assert.False(arbiter.Revive(Lamb, Goat));
            arbiter.Rise(Goat);
            Assert.True(arbiter.IsDown(Goat));
            arbiter.Clear();
            Assert.False(arbiter.IsDown(Goat));
            Assert.Equal(FallOutcome.Down, arbiter.Fall(Lamb, false));
        }

        [Fact]
        public void Knockout_SelfReviveOnlyHelpsTheLastOneStanding()
        {
            KnockoutArbiter arbiter = new KnockoutArbiter();
            Assert.Equal(FallOutcome.Down, arbiter.Fall(Lamb, true));
            Assert.Equal(FallOutcome.SelfRevive, arbiter.Fall(Goat, true));
            Assert.False(arbiter.IsDown(Goat));
            Assert.Equal(FallOutcome.RunOver, arbiter.Fall(Goat, false));
        }

        [Fact]
        public void Revive_NeedsAStandingReviverAndADownedTarget_AndHappensOnce()
        {
            KnockoutArbiter arbiter = new KnockoutArbiter();
            Assert.False(arbiter.Revive(Goat, Lamb));
            arbiter.Fall(Lamb, false);
            Assert.False(arbiter.Revive(Lamb, Lamb));
            Assert.False(arbiter.Revive(byte.MaxValue, Lamb));
            Assert.True(arbiter.Revive(Goat, Lamb));
            Assert.False(arbiter.Revive(Goat, Lamb));
            Assert.Equal(FallOutcome.Down, arbiter.Fall(Goat, false));
            arbiter.Rise(Goat);
            Assert.False(arbiter.IsDown(Goat));
        }

        // ---------------- PACKETS ----------------

        [Fact]
        public void HitEvent_RoundTrips()
        {
            EnemyHitEvent hit = new EnemyHitEvent
            {
                Room = Room, Id = 3, Sequence = 9, Source = HitSource.Client, Damage = 2.5f, HpAfter = -1f, TotalHp = 20f, Died = true,
                X = 1f, Y = 2f, Z = 3f, AttackType = 4, AttackFlags = 257, EnemiesLeft = 6, Random0 = -1, Random1 = 2, Random2 = 3, Random3 = int.MinValue
            };
            NetReader r = new NetReader(hit.Serialize());
            Assert.Equal(PacketType.EnemyHealthEvent, r.ReadPacketType());
            Assert.Equal(hit, EnemyHitEvent.Deserialize(r));
            Assert.Equal(0, r.Remaining);
        }

        [Fact]
        public void Descriptor_RoundTrips()
        {
            EnemyDescriptor enemy = new EnemyDescriptor
            {
                Id = 12, Name = "Enemy Swordsman", Path = "Enemies#0\nEnemy Swordsman#2", X = 1f, Y = -2f, Z = 0.5f, Scale = 1.25f, Modifier = 2, FromSpawner = true,
                Vitals = new EnemyVitals { Hp = 4f, TotalHp = 9f, Flags = EnemyFlags.Active | EnemyFlags.Shielded, Ailments = EnemyAilments.Burn }
            };
            NetWriter w = new NetWriter(64);
            enemy.Write(w);
            NetReader r = new NetReader(w.ToArray());
            Assert.Equal(enemy, EnemyDescriptor.Read(r));
            Assert.Equal(0, r.Remaining);
        }

        [Fact]
        public void Motion_FullPacketStaysUnreliable_AndCarriesItsSlice()
        {
            List<EnemyMotion> all = new List<EnemyMotion>();
            for (int i = 0; i < EnemyMotion.MaxPerPacket + 2; i++) all.Add(new EnemyMotion { Id = i, X = i, Facing = 90f });
            byte[] full = EnemyMotion.Serialize(Room, 5, all, 0, EnemyMotion.MaxPerPacket);
            Assert.True(full.Length <= 1000);

            NetReader r = new NetReader(EnemyMotion.Serialize(Room, 5, all, EnemyMotion.MaxPerPacket, 2));
            Assert.Equal(PacketType.EnemyBatchSync, r.ReadPacketType());
            Assert.Equal(Room, r.ReadUInt32());
            Assert.Equal(5u, r.ReadUInt32());
            Assert.Equal(2, EncounterPackets.ReadCount(r, EnemyMotion.Bytes));
            Assert.Equal(all[EnemyMotion.MaxPerPacket], EnemyMotion.Read(r));
        }

        [Fact]
        public void ReadCount_RejectsMoreEntriesThanThePacketHolds()
        {
            NetWriter w = new NetWriter(8);
            w.WriteUInt16(ushort.MaxValue);
            w.WriteInt32(0);
            Assert.Throws<InvalidDataException>(() => EncounterPackets.ReadCount(new NetReader(w.ToArray()), 4));
        }

        [Theory]
        [InlineData(EncounterMessage.Roster, false, true)]
        [InlineData(EncounterMessage.ReviveRefused, false, true)]
        [InlineData(EncounterMessage.RoomReady, true, false)]
        [InlineData(EncounterMessage.StatusClaim, true, false)]
        [InlineData(EncounterMessage.CurseCast, true, true)]
        public void Messages_OnlyReachTheRoleTheyAreFor(EncounterMessage message, bool host, bool client)
        {
            Assert.Equal(host, EncounterPackets.IsForRole(message, isHost: true));
            Assert.Equal(client, EncounterPackets.IsForRole(message, isHost: false));
        }

        [Fact]
        public void RoomKey_TellsFloorsAndCoordinatesApart()
        {
            EncounterScope scope = new EncounterScope { Location = 7, Seed = 1234, Floor = 1, X = 2, Y = 3 };
            NetWriter w = new NetWriter(32);
            scope.Write(w);
            Assert.Equal(scope, EncounterScope.Read(new NetReader(w.ToArray())));
            EncounterScope floor = scope, swapped = scope;
            floor.Floor = 2;
            (swapped.X, swapped.Y) = (3, 2);
            Assert.NotEqual(scope.Key, floor.Key);
            Assert.NotEqual(scope.Key, swapped.Key);
        }
    }
}
