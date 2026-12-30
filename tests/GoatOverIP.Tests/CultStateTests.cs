using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public class CultStateTests
    {
        public enum Stage { None, Met, Done }

        public class Thought
        {
            public string Kind;
            public int Quantity;
        }

        public class Animal
        {
            public int ID;
            public float Hunger;
            public string Name;
        }

        public class Cult
        {
            public bool Flag;
            public int Kills;
            public int StoryPosition;
            public float Faith = 50f;
            public string Name = "Lamb";
            public Stage Stage;
            public List<int> Unlocks = new List<int>();
            public List<int> Drops = new List<int>();
            public List<Thought> Thoughts = new List<Thought>();
            public List<Animal> Animals = new List<Animal>();
            public Dictionary<int, int> Uses = new Dictionary<int, int>();
            private float _hidden = 1f;
            public float Hidden { get => _hidden; set => _hidden = value; }
        }

        private sealed class Json : IStateCodec
        {
            private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { IncludeFields = true };
            public byte[] Encode<V>(V value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
            public V Decode<V>(byte[] bytes) => JsonSerializer.Deserialize<V>(bytes, Options);
        }

        private static readonly RecordSchema<Cult> Schema = new RecordSchema<Cult>(RecordSchema<Cult>.FromFields(
            typeof(Cult).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic),
            new Json(), field => field.Name switch
            {
                "Kills" => new SlotRule { Merge = MergeRule.Add },
                "Drops" => new SlotRule { Merge = MergeRule.Bag },
                "Faith" => new SlotRule { Epsilon = 1f },
                _ => default
            }));

        // Two machines and the messages on their way between them.
        private sealed class Pair
        {
            public readonly Cult Host = new Cult(), Client = new Cult();
            private RecordReplica<Cult> _host, _client;
            private uint _sequence, _handled;
            public readonly Queue<(uint, List<(int, byte[])>)> ToHost = new(), ToClient = new();

            public Pair Join()
            {
                _host = new RecordReplica<Cult>(Schema, Host);
                _client = new RecordReplica<Cult>(Schema, Client);
                return this;
            }

            public void ClientSends()
            {
                var changes = new List<(int, byte[])>();
                _client.CollectChanges(_sequence + 1, (slot, bytes) => changes.Add((slot, bytes)));
                if (changes.Count > 0) ToHost.Enqueue((++_sequence, changes));
            }

            public int HostSends()
            {
                var values = new List<(int, byte[])>();
                _host.CollectValues((slot, bytes) => values.Add((slot, bytes)));
                if (values.Count > 0) ToClient.Enqueue((_handled, values));
                return values.Count;
            }

            public void HostReceives()
            {
                (uint stamp, List<(int, byte[])> changes) = ToHost.Dequeue();
                foreach ((int slot, byte[] bytes) in changes) _host.Merge(slot, bytes);
                _handled = stamp;
            }

            public void ClientReceives()
            {
                (uint handled, List<(int, byte[])> values) = ToClient.Dequeue();
                var changes = new List<(int, byte[])>();
                foreach ((int slot, byte[] bytes) in values)
                    _client.Apply(slot, bytes, handled, _sequence + 1, (s, b) => changes.Add((s, b)));
                if (changes.Count > 0) ToHost.Enqueue((++_sequence, changes));
            }

            public void ClientReplays(System.Action action)
            {
                ClientSends();
                action();
                var refresh = new List<int>();
                _client.Discard(refresh);
                foreach (int slot in refresh) _host.MarkDue(slot);
            }

            public void Settle()
            {
                for (int i = 0; i < 10; i++)
                {
                    ClientSends();
                    HostSends();
                    while (ToHost.Count > 0) HostReceives();
                    while (ToClient.Count > 0) ClientReceives();
                }
            }

            public void AssertSame() => Assert.Equal(
                JsonSerializer.Serialize(Host, new JsonSerializerOptions { IncludeFields = true }),
                JsonSerializer.Serialize(Client, new JsonSerializerOptions { IncludeFields = true }));
        }

        [Fact]
        public void EveryKindOfFieldTravelsBothWays()
        {
            var p = new Pair().Join();
            p.Host.Flag = true;
            p.Host.Stage = Stage.Met;
            p.Host.Uses[4] = 2;
            p.Client.Name = null;
            p.Client.Hidden = 7f;
            p.Client.Unlocks.Add(3);
            p.Settle();
            Assert.Equal((true, Stage.Met, 2), (p.Client.Flag, p.Client.Stage, p.Client.Uses[4]));
            Assert.Null(p.Host.Name);
            Assert.Equal(7f, p.Host.Hidden);
            Assert.Equal(new[] { 3 }, p.Host.Unlocks);
            p.AssertSame();
        }

        [Fact]
        public void CountersAddUpWhenBothPlayersChangeThem()
        {
            var p = new Pair().Join();
            p.Host.Kills += 3;
            p.Client.Kills += 2;
            p.ClientSends();
            p.HostSends();
            p.ClientReceives();
            p.HostReceives();
            p.Settle();
            Assert.Equal(5, p.Host.Kills);
            p.AssertSame();
        }

        [Fact]
        public void OldHostValueDoesNotUndoAClientChangeInFlight()
        {
            var p = new Pair().Join();
            p.Host.Name = "Early";
            p.HostSends();
            p.Client.Name = "Late";
            p.ClientSends();
            p.ClientReceives();
            Assert.Equal("Late", p.Client.Name);
            p.Settle();
            Assert.Equal("Late", p.Host.Name);
            p.AssertSame();
        }

        [Fact]
        public void HostAnswersEvenWhenBothEndOnDifferentValues()
        {
            var p = new Pair().Join();
            p.Client.StoryPosition = 1;
            p.ClientSends();
            p.HostReceives();
            p.Host.StoryPosition = 2;
            p.Settle();
            Assert.Equal(2, p.Client.StoryPosition);
            p.AssertSame();
        }

        [Fact]
        public void BothPlayersAddingAndRemovingListEntries()
        {
            var p = new Pair();
            foreach (Cult cult in new[] { p.Host, p.Client }) cult.Unlocks.AddRange(new[] { 1, 2, 3 });
            p.Join();
            p.Host.Unlocks.Add(10);
            p.Host.Unlocks.Remove(1);
            p.Client.Unlocks.Add(20);
            p.Client.Unlocks.Add(10);
            p.Client.Unlocks.Remove(2);
            p.Settle();
            Assert.Equal(new[] { 3, 10, 20 }, p.Host.Unlocks.OrderBy(x => x));
            p.AssertSame();
        }

        [Fact]
        public void RepeatedEntriesAreKeptWhereTheyCount()
        {
            var p = new Pair().Join();
            p.Host.Drops.Add(5);
            p.Client.Drops.Add(5);
            p.Settle();
            Assert.Equal(new[] { 5, 5 }, p.Host.Drops);
            p.AssertSame();
        }

        [Fact]
        public void RecordsKeepTheirObjectWhenTheListAroundThemMoves()
        {
            var p = new Pair();
            foreach (Cult cult in new[] { p.Host, p.Client })
                for (int id = 1; id <= 3; id++) cult.Animals.Add(new Animal { ID = id, Name = "A" + id });
            p.Join();
            Animal third = p.Client.Animals[2];
            p.Host.Animals.RemoveAt(0);
            p.Host.Animals[1].Hunger = 9f;
            p.Settle();
            Assert.Same(third, p.Client.Animals[1]);
            Assert.Equal((3, 9f), (third.ID, third.Hunger));
            p.AssertSame();
        }

        [Fact]
        public void ClientRemovesARecordTheHostChangedMeanwhile()
        {
            var p = new Pair();
            foreach (Cult cult in new[] { p.Host, p.Client }) cult.Animals.Add(new Animal { ID = 7 });
            p.Join();
            p.Host.Animals[0].Hunger = 3f;
            p.Client.Animals.Clear();
            p.Settle();
            Assert.Empty(p.Host.Animals);
            p.AssertSame();
        }

        [Fact]
        public void ClientStacksAThoughtWhileTheHostAddsAnother()
        {
            var p = new Pair();
            foreach (Cult cult in new[] { p.Host, p.Client }) cult.Thoughts.Add(new Thought { Kind = "Meal", Quantity = 1 });
            p.Join();
            p.Client.Thoughts[0].Quantity = 2;
            p.Host.Thoughts.Add(new Thought { Kind = "Sermon", Quantity = 1 });
            p.Settle();
            Assert.Equal(new[] { "Meal2", "Sermon1" }, p.Host.Thoughts.Select(t => t.Kind + t.Quantity));
            p.AssertSame();
        }

        [Fact]
        public void ReplayOnTheClientCountsOnce()
        {
            var p = new Pair().Join();
            p.Host.Kills++;
            p.HostSends();
            p.ClientReplays(() => p.Client.Kills++);
            p.Settle();
            Assert.Equal((1, 1), (p.Host.Kills, p.Client.Kills));

            // The other order: the value is here before the replay.
            p.Host.Kills++;
            p.Settle();
            p.ClientReplays(() => p.Client.Kills++);
            p.Settle();
            Assert.Equal((2, 2), (p.Host.Kills, p.Client.Kills));
        }

        [Fact]
        public void SimulationDriftIsQuietButReachingZeroIsNot()
        {
            var p = new Pair().Join();
            p.Host.Faith -= 0.4f;
            Assert.Equal(0, p.HostSends());
            p.Host.Faith = 0.5f;
            Assert.Equal(1, p.HostSends());
            p.Host.Faith = 0f;
            Assert.Equal(1, p.HostSends());
        }

        [Fact]
        public void SettledMachinesStaySilent()
        {
            var p = new Pair().Join();
            p.Client.Animals.Add(new Animal { ID = 1 });
            p.Host.Uses[1] = 1;
            p.Settle();
            p.ClientSends();
            Assert.Empty(p.ToHost);
            Assert.Equal(0, p.HostSends());
        }
    }
}
