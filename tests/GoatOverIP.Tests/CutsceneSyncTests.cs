using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class CutsceneSyncTests
    {
        private const byte Host = ProtocolConstants.HostPlayerId;
        private const byte Client = ProtocolConstants.FirstClientPlayerId;

        private static CutsceneScript Dialogue(int lines, int responses = 0, ulong key = 42)
        {
            CutsceneScript script = new CutsceneScript { Key = key, EndsInChoice = responses > 0 };
            for (int i = 0; i < lines; i++) script.Entries.Add(new CutsceneEntry { Term = "Line/" + i });
            for (int i = 0; i < responses; i++) script.Responses.Add("Answer/" + i);
            return script;
        }

        [Fact]
        public void BothPlayersPressingOnTheSameLine_AdvancesOnce()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Host, Dialogue(3), 0).Epoch;
            host.Open(Client, Dialogue(3), 0);

            Assert.True(host.Advance(42, epoch, 0, 1, out _));
            Assert.True(host.Advance(42, epoch, 0, 1, out CutsceneLine line));

            Assert.Equal(1, line.Position);
        }

        [Fact]
        public void PartnerOpeningLate_CatchesUpToTheCommittedLine()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            CutsceneLine first = host.Open(Client, Dialogue(4), 0);
            host.Advance(42, first.Epoch, 0, 1, out _);
            host.Advance(42, first.Epoch, 1, 2, out _);

            CutsceneCursor late = new CutsceneCursor();
            late.Open(42, 0);
            Assert.True(late.Apply(host.Open(Host, Dialogue(4), 3)));

            Assert.Equal(2, late.Position);
            Assert.Equal(CutscenePress.Wait, late.Press(0, 3));
            Assert.Equal(CutscenePress.Send, late.Press(2, 3));
        }

        [Fact]
        public void Choice_NeedsAnAnswer_AndTheFirstAnswerWins()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Host, Dialogue(2, responses: 2), 0).Epoch;
            host.Answer(42, epoch, 0, 1, out CutsceneLine early);
            Assert.Equal(-1, early.Answer);

            host.Advance(42, epoch, 0, 1, out _);
            host.Advance(42, epoch, 1, 1, out CutsceneLine last);
            Assert.Equal(1, last.Position);

            host.Answer(42, epoch, 7, 2, out CutsceneLine invalid);
            Assert.Equal(-1, invalid.Answer);
            host.Answer(42, epoch, 1, 2, out _);
            host.Answer(42, epoch, 0, 2, out CutsceneLine line);
            Assert.Equal(1, line.Answer);
        }

        [Fact]
        public void RepeatingADialogue_IsNotSkippedByTheFinishedRun()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            CutsceneCursor client = new CutsceneCursor();
            client.Open(42, 0);
            client.Apply(host.Open(Client, Dialogue(1), 0));
            host.Advance(42, client.Epoch, 0, 1, out CutsceneLine finished);
            host.Close(Client, 42, client.Epoch);
            client.Close();

            client.Open(42, 0);
            Assert.False(client.Apply(finished));
            Assert.True(client.Apply(host.Open(Client, Dialogue(1), 2)));
            Assert.Equal(0, client.Position);
        }

        [Fact]
        public void NativeDialogueReplacingItsMirror_KeepsTheSharedLine()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Host, Dialogue(3), 0).Epoch;
            CutsceneCursor client = new CutsceneCursor();
            client.Open(42, 0);
            Assert.True(host.Join(Client, 42, 1, out CutsceneLine line));
            client.Apply(line);
            host.Advance(42, epoch, 0, 2, out _);

            client.Close(finished: false);
            host.Close(Client, 42, epoch);
            client.Open(42, 0);

            Assert.True(client.Apply(host.Open(Client, Dialogue(3), 3)));
            Assert.Equal(epoch, client.Epoch);
            Assert.Equal(1, client.Position);
        }

        [Fact]
        public void DialogueFinishedLongAgo_DoesNotSkipANewOne()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Host, Dialogue(1), 0).Epoch;
            host.Advance(42, epoch, 0, 1, out _);
            host.Close(Host, 42, epoch);

            CutsceneLine soon = host.Open(Client, Dialogue(1), 5);
            Assert.Equal(1, soon.Position);

            host.Close(Client, 42, soon.Epoch);
            uint second = host.Open(Host, Dialogue(1), 10).Epoch;
            host.Advance(42, second, 0, 11, out _);
            host.Close(Host, 42, second);
            Assert.Equal(0, host.Open(Client, Dialogue(1), 11 + CutsceneArbiter.RetainSeconds + 1).Position);
        }

        [Fact]
        public void UnansweredPress_HandsTheDialogueBackToThePlayer()
        {
            CutsceneCursor client = new CutsceneCursor();
            client.Open(42, 0);

            Assert.Equal(CutscenePress.Send, client.Press(0, 10));
            Assert.Equal(CutscenePress.Wait, client.Press(0, 11));
            Assert.Equal(CutscenePress.Local, client.Press(0, 10 + CutsceneCursor.ReplyTimeoutSeconds));
            Assert.Equal(CutscenePress.Local, client.Press(1, 14));
        }

        [Fact]
        public void DoctrineCards_AreAnsweredLikeAnyOtherChoice()
        {
            CutsceneScript script = Dialogue(1);
            script.EndsInChoice = true;
            script.Doctrines.Add(new CutsceneDoctrine { Category = 5, Level = 1, First = true });
            script.Doctrines.Add(new CutsceneDoctrine { Category = 5, Level = 1 });
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Host, script, 0).Epoch;

            host.Answer(42, epoch, 2, 1, out CutsceneLine invalid);
            Assert.Equal(-1, invalid.Answer);
            host.Answer(42, epoch, 1, 1, out _);
            host.Answer(42, epoch, 0, 1, out CutsceneLine line);
            Assert.Equal(1, line.Answer);
        }

        [Fact]
        public void DialogueTheHostNoLongerKnows_IsReported()
        {
            CutsceneArbiter host = new CutsceneArbiter();
            uint epoch = host.Open(Client, Dialogue(2), 0).Epoch;
            host.Clear();

            Assert.False(host.Advance(42, epoch, 0, 1, out _));
            Assert.False(host.Join(Host, 42, 1, out _));
        }

        [Theory]
        [InlineData("FirstMiniBossIntro", false, true)]
        [InlineData("Interaction_SimpleConversation", true, true)]
        [InlineData("RitualSacrifice", true, true)]
        [InlineData("interaction_FollowerInteraction", true, false)]
        [InlineData("interaction_FollowerInteraction", false, false)]
        [InlineData("Interaction_Cauldron", true, false)]
        [InlineData("Interaction_ShopKeeper", false, false)]
        [InlineData(null, false, false)]
        public void OnlyStoryIsShared(string owner, bool atHome, bool shared) =>
            Assert.Equal(shared, CutscenePolicy.IsShared(owner, atHome));

        [Theory]
        [InlineData("DMD<Interaction_TempleAltar::OnInteract>", "Interaction_TempleAltar")]
        [InlineData("DMD<MMTools.MMConversation::Play>", "MMConversation")]
        [InlineData("DMD<Interaction_Fishing+<BeganFishingIE>d__126::MoveNext>", "Interaction_Fishing")]
        [InlineData("DMD<MMTools.MMConversation/<Run>d__3::MoveNext>", "MMConversation")]
        [InlineData("OnInteract", null)]
        public void PatchedMethodsKeepTheirOwner(string method, string owner) =>
            Assert.Equal(owner, CutscenePolicy.OwnerFromPatchedName(method));

        [Fact]
        public void Script_RoundTripsAndRejectsHostileSizes()
        {
            CutsceneScript script = Dialogue(2, responses: 1, key: 0xFEDCBA9876543210);
            script.Scope = new CutsceneScope(7, 2, -1);
            script.GoatLeads = true;
            CutsceneEntry entry = script.Entries[1];
            entry.Speaker = new CutsceneObjectRef { Kind = CutsceneActor.Scene, Path = "Room/NPC", X = 1.5f };
            entry.FollowerId = 666;
            script.Entries[1] = entry;
            script.Doctrines.Add(new CutsceneDoctrine { Category = 5, Level = 3, First = true });
            NetWriter w = new NetWriter(256);
            script.Write(w);

            NetReader r = new NetReader(w.ToArray());
            CutsceneScript copy = CutsceneScript.Read(r);

            Assert.False(r.HasMore);
            Assert.Equal(script.Key, copy.Key);
            Assert.Equal(script.Scope, copy.Scope);
            Assert.True(copy.EndsInChoice);
            Assert.True(copy.GoatLeads);
            Assert.Equal("Room/NPC", copy.Entries[1].Speaker.Path);
            Assert.Equal(666, copy.Entries[1].FollowerId);
            Assert.Equal(new List<string> { "Answer/0" }, copy.Responses);
            Assert.Equal(5, copy.Doctrines[0].Category);
            Assert.Equal(3, copy.Doctrines[0].Level);
            Assert.True(copy.Doctrines[0].First);

            NetWriter hostile = new NetWriter(64);
            script.Scope.Write(hostile);
            hostile.WriteInt64(1);
            hostile.WriteInt32(0);
            hostile.WriteBool(false);
            hostile.WriteBool(false);
            hostile.WriteInt32(int.MaxValue);
            Assert.Throws<InvalidDataException>(() => CutsceneScript.Read(new NetReader(hostile.ToArray())));
        }
    }
}
