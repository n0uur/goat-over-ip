using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class StorySyncTests
    {
        private const byte Host = ProtocolConstants.HostPlayerId;
        private const byte Client = ProtocolConstants.FirstClientPlayerId;
        private const ulong Key = 7;

        private static CutsceneScript SpareOrMurder()
        {
            CutsceneScript script = new CutsceneScript { Key = Key, EndsInChoice = true };
            script.Entries.Add(new CutsceneEntry());
            script.Responses.Add("Spare");
            script.Responses.Add("Murder");
            return script;
        }

        private static StoryTravel To(string from, string scene, uint id) => new StoryTravel { Id = id, FromScene = from, Scene = scene };

        // ---------------- CHOICES ----------------

        [Fact]
        public void CompetingChoices_BothMachinesGetTheFirstAnswer()
        {
            CutsceneArbiter arbiter = new CutsceneArbiter();
            CutsceneCursor host = new CutsceneCursor(), client = new CutsceneCursor();
            host.Open(Key, 0);
            client.Open(Key, 0);
            host.Apply(arbiter.Open(Host, SpareOrMurder(), 0));
            client.Apply(arbiter.Open(Client, SpareOrMurder(), 0));

            arbiter.Answer(Key, client.Epoch, 1, 1, out CutsceneLine first);
            arbiter.Answer(Key, host.Epoch, 0, 1, out CutsceneLine second);
            client.Apply(first);
            host.Apply(second);

            Assert.Equal(1, client.Answer);
            Assert.Equal(1, host.Answer);
        }

        [Fact]
        public void ChoiceAfterTimeout_IsAskedAgainInsteadOfDecidedAlone()
        {
            CutsceneCursor client = new CutsceneCursor();
            client.Open(Key, 0);
            Assert.Equal(CutscenePress.Send, client.Press(0, 0, irreversible: true));
            Assert.Equal(CutscenePress.Wait, client.Press(0, 1, irreversible: true));
            Assert.Equal(CutscenePress.Send, client.Press(0, 60, irreversible: true));
            Assert.False(client.Released);
        }

        [Fact]
        public void HostLeavingTheScene_StillDecidesThePartnersChoice()
        {
            CutsceneArbiter arbiter = new CutsceneArbiter();
            uint epoch = arbiter.Open(Client, SpareOrMurder(), 0).Epoch;
            arbiter.Open(Host, SpareOrMurder(), 0);

            arbiter.LeaveScene(Host, 5);

            Assert.True(arbiter.Answer(Key, epoch, 0, 6, out CutsceneLine line));
            Assert.Equal(0, line.Answer);
        }

        [Fact]
        public void PartnerReachingTheChoiceLate_GetsTheDecisionAlreadyMade()
        {
            CutsceneArbiter arbiter = new CutsceneArbiter();
            uint epoch = arbiter.Open(Host, SpareOrMurder(), 0).Epoch;
            arbiter.Answer(Key, epoch, 1, 1, out _);
            arbiter.Close(Host, Key, epoch);

            double late = 1 + CutsceneArbiter.RetainSeconds + 10;
            CutsceneCursor client = new CutsceneCursor();
            client.Open(Key, 0);
            Assert.True(client.Apply(arbiter.Open(Client, SpareOrMurder(), late)));
            Assert.Equal(1, client.Answer);
        }

        [Fact]
        public void HostGone_GivesTheChoiceBackToThePlayer()
        {
            CutsceneCursor client = new CutsceneCursor();
            client.Open(Key, 0);
            client.Press(0, 0, irreversible: true);
            client.Reset();
            Assert.Equal(CutscenePress.Local, client.Press(0, 1, irreversible: true));
        }

        // ---------------- SCENE CHANGES ----------------

        [Theory]
        [InlineData("Dungeon Final", "QuoteScreen", true)]
        [InlineData("QuoteScreen", "Credits", true)]
        [InlineData("Credits", "Base Biome 1", true)]
        [InlineData("Base Biome 1", "Dungeon5", true)]
        [InlineData("Dungeon1", "Base Biome 1", true)]
        [InlineData("Base Biome 1", "Hub-Shore", false)]
        [InlineData("Dungeon Ratau Home", "Base Biome 1", false)]
        [InlineData("Credits", "Main Menu", false)]
        [InlineData("Dungeon1", "-1", false)]
        public void OnlyStoryAndRunsTakeBothPlayers(string from, string to, bool both) => Assert.Equal(both, StoryTravelRule.TakesBoth(from, to));

        [Fact]
        public void BothRunningTheSameEnding_NobodyIsMovedTwice()
        {
            TravelBook client = new TravelBook();
            client.Receive(To("Dungeon Final", "QuoteScreen", 1), fromHost: true, 0);
            client.Announce(To("Dungeon Final", "QuoteScreen", 0));

            Assert.Equal(TravelStep.Wait, client.Step("Dungeon Final", transitionPlaying: true, sequenceRunning: true, 20));
            client.SceneLoaded();
            Assert.Equal(TravelStep.None, client.Step("QuoteScreen", false, false, 21));
            Assert.False(client.HasPending);
        }

        [Fact]
        public void PlayerOutsideTheSequence_FollowsOnce()
        {
            TravelBook client = new TravelBook();
            client.Receive(To("Dungeon1", "Base Biome 1", 1), fromHost: true, 0);

            Assert.Equal(TravelStep.Follow, client.Step("Dungeon1", false, false, TravelBook.Grace));
            Assert.Equal(TravelStep.None, client.Step("Dungeon1", false, false, 2));
            Assert.False(client.Receive(To("Dungeon1", "Base Biome 1", 1), fromHost: true, 3));
        }

        [Fact]
        public void OwnEndingStillPlaying_GetsTimeToFinishByItself()
        {
            TravelBook client = new TravelBook();
            client.Receive(To("Dungeon1", "QuoteScreen", 1), fromHost: true, 0);
            Assert.Equal(TravelStep.Wait, client.Step("Dungeon1", false, sequenceRunning: true, 5));
            Assert.Equal(TravelStep.Follow, client.Step("Dungeon1", false, sequenceRunning: true, TravelBook.SequenceGrace));
        }

        [Fact]
        public void BothLeavingForDifferentScenes_EndInTheHostsOne()
        {
            TravelBook host = new TravelBook(), client = new TravelBook();
            StoryTravel hosts = host.Announce(To("Dungeon1", "Base Biome 1", 0));
            StoryTravel clients = client.Announce(To("Dungeon1", "Dungeon2", 0));

            Assert.False(host.Receive(clients, fromHost: false, 0));
            Assert.True(client.Receive(hosts, fromHost: true, 0));
            client.SceneLoaded();
            Assert.Equal(TravelStep.Follow, client.Step("Dungeon2", false, false, 5));
        }

        [Fact]
        public void JoiningDuringAnEnding_FollowsFromAnyScene()
        {
            TravelBook late = new TravelBook();
            late.Receive(To("Base Biome 1", "Credits", 9), fromHost: true, 100);
            Assert.Equal(TravelStep.Wait, late.Step("Base Biome 1", transitionPlaying: true, false, 101));
            Assert.Equal(TravelStep.Follow, late.Step("Base Biome 1", false, false, 102));
        }

        [Fact]
        public void TravelToTheSameScene_WaitsForTheReload()
        {
            TravelBook client = new TravelBook();
            client.Receive(To("Dungeon5", "Dungeon5", 1), fromHost: true, 0);
            Assert.Equal(TravelStep.Wait, client.Step("Dungeon5", true, false, 1));
            client.SceneLoaded();
            Assert.Equal(TravelStep.None, client.Step("Dungeon5", false, false, 2));
        }

        [Fact]
        public void EndingScene_WaitsForTheSlowLoaderButNotForever()
        {
            SceneBarrier barrier = new SceneBarrier();
            barrier.Enter(100);
            Assert.False(barrier.MayLeave("QuoteScreen", "Dungeon Final", 110));
            Assert.True(barrier.MayLeave("QuoteScreen", "QuoteScreen", 111));
            Assert.True(barrier.MayLeave("QuoteScreen", "Dungeon Final", 100 + SceneBarrier.MaxWaitSeconds));
        }

        // ---------------- CEREMONIES ----------------

        [Fact]
        public void RepeatedCeremonyMessages_HaveNoSecondResult()
        {
            CeremonyBook book = new CeremonyBook();
            Assert.Equal(CeremonyReply.Start, book.Request(1, altarFree: true, 0));
            int menu = book.OpenMenu(new[] { 10, 11 }, cancellable: false);

            Assert.False(book.Answer(1, menu, 99));
            Assert.False(book.Answer(1, menu, -1));
            Assert.True(book.Answer(1, menu, 10));
            Assert.False(book.Answer(1, menu, 11));

            Assert.Equal(1, book.Finish());
            Assert.Equal(CeremonyReply.Ignored, book.Request(1, altarFree: true, 5));
        }

        [Fact]
        public void AnswerForAnEarlierMenu_DoesNotPickInTheNextOne()
        {
            CeremonyBook book = new CeremonyBook();
            book.Request(1, true, 0);
            int first = book.OpenMenu(new[] { 10 }, true);
            book.CloseMenu();
            int second = book.OpenMenu(new[] { 10 }, true);

            Assert.False(book.Answer(1, first, 10));
            Assert.True(book.Answer(1, second, 10));
        }

        [Fact]
        public void BusyAltar_QueuesTheCeremonyForAMoment()
        {
            CeremonyBook book = new CeremonyBook();
            Assert.Equal(CeremonyReply.Queued, book.Request(1, altarFree: false, 0));
            Assert.Null(book.TryStartQueued(altarFree: false, 1));
            Assert.True(book.TryStartQueued(altarFree: true, 2));
            Assert.Equal(1, book.Active);
            book.Finish();

            book.Request(2, altarFree: false, 10);
            Assert.False(book.TryStartQueued(altarFree: false, 10 + CeremonyBook.QueueSeconds));
            Assert.Null(book.TryStartQueued(altarFree: true, 20));
            Assert.False(book.IsRunning);
        }

        [Fact]
        public void PartnerDeclining_AllowsOneCeremonyAlone()
        {
            TempleCoordinator proposer = new TempleCoordinator();
            int id = proposer.CreateProposal(Host, "Lamb", 0).ProposalId;
            Assert.False(proposer.TakeAlone());
            proposer.HandleResponse(id, accepted: false);
            Assert.True(proposer.TakeAlone());
            Assert.False(proposer.TakeAlone());

            TempleCoordinator invited = new TempleCoordinator();
            invited.SetRemoteProposal(new PendingTempleProposal { ProposalId = 3, ExpiresAtSeconds = 10 });
            Assert.True(invited.CheckExpired(11));
            Assert.False(invited.TakeAlone());
        }

        [Fact]
        public void FollowersOfAPartnersCeremony_AreReleasedWhenItEnds()
        {
            FollowerHolds holds = new FollowerHolds();
            List<int> taken = new List<int>(), released = new List<int>();
            holds.Update(new HashSet<int> { 1, 2 }, taken, released);
            holds.Update(new HashSet<int> { 2, 3 }, taken, released);
            Assert.Equal(new[] { 1, 2, 3 }, taken);
            Assert.Equal(new[] { 1 }, released);

            holds.Update(new HashSet<int>(), taken, released);
            Assert.Equal(3, released.Count);
            Assert.False(holds.Contains(2));
        }

        // ---------------- PACKETS ----------------

        [Fact]
        public void Travel_KeepsWhatTheOtherMachineNeedsToBuildTheSameRun()
        {
            NetWriter w = new NetWriter(256);
            new StoryTravel
            {
                Id = 4, FromScene = "Base Biome 1", Scene = "Dungeon6", Title = "", Duration = 1f, StartsRun = true, RunName = "",
                RunLocation = 9, Seed = -123, Layer = 3, PreviousLayer = 2, UseAllLayers = true, EndlessLevel = 1, ScenarioType = -1,
                Quotes = new List<int> { 5 }
            }.Write(w);

            NetReader r = new NetReader(w.ToArray());
            StoryTravel copy = StoryTravel.Read(r);

            Assert.False(r.HasMore);
            Assert.Equal(-123, copy.Seed);
            Assert.Equal(3, copy.Layer);
            Assert.Equal(9, copy.RunLocation);
            Assert.True(copy.UseAllLayers);
            Assert.Equal(new List<int> { 5 }, copy.Quotes);
        }

        [Fact]
        public void Packets_RejectAbsurdSizesBeforeReadingThem()
        {
            NetWriter ids = new NetWriter(8);
            ids.WriteInt32(int.MaxValue);
            Assert.Throws<InvalidDataException>(() => CeremonyLists.ReadIds(new NetReader(ids.ToArray())));

            NetWriter travel = new NetWriter(64);
            new StoryTravel { FromScene = "", Scene = "", Title = "", Duration = float.NaN }.Write(travel);
            Assert.Throws<InvalidDataException>(() => StoryTravel.Read(new NetReader(travel.ToArray())));
        }
    }
}
