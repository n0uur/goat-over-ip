using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Sync;
using Data.Serialization;
using MessagePack;

namespace GoatOverIP.Plugin.Runtime
{
    // Which saved fields are replicated and how two players' changes to them combine.
    internal static class CultSchema
    {
        // The game's save format, without compressing every small value.
        internal sealed class GameCodec : IStateCodec
        {
            private static readonly MessagePackSerializerOptions Options =
                MPSerialization.options.WithCompression(MessagePackCompression.None);
            public byte[] Encode<V>(V value) => MessagePackSerializer.Serialize(value, Options);
            public V Decode<V>(byte[] bytes) => MessagePackSerializer.Deserialize<V>(bytes, Options);
        }

        internal static readonly IStateCodec Codec = new GameCodec();

        // Per machine or per player, or replicated by a dedicated service (named behind each group).
        private static readonly HashSet<string> LocalCultFields = new HashSet<string>
        {
            // Saving and ID counters.
            "AllowSaving", "DisableSaving", "FollowerID", "StructureID", "AnimalID", "ObjectiveGroupID", "SaveUniqueID", "CheatHistory",
            // WorldSyncService: clock, season, weather, inventory.
            "PauseGameTime", "CurrentDayIndex", "CurrentPhaseIndex", "CurrentGameTime", "CurrentSeason", "PreviousSeason", "SeasonTimestamp",
            "WeatherType", "WeatherStrength", "items", "itemsDungeon", "Souls", "CompletedDoctrineStones", "DiscipleAbilityPoints",
            // Where this machine is.
            "CurrentRoomCoordinates", "TimeInGame", "dungeonRunDuration", "DUNGEON_TIME", "currentCategory", "SimpleInventoryItem",
            "WorldMapCurrentSelection", "WeaponSelectionPositions", "LastSimpleGuardianAttacked", "LastSimpleGuardianRingProjectiles",
            "LastSimpleGuardianPatternShot", "LastArcherShot",
            // This player's interface: badges, history, sorting, tracked quests.
            "Alerts", "NotificationHistory", "ItemSelectorCategories", "TrackedObjectiveGroupIDs", "DateLastScreenshot",
            // The host's Twitch account.
            "TwitchSettings", "TwitchSecretKey", "TwitchToken", "ChannelID", "ChannelName", "ReadTwitchMessages", "TwitchNextHHEvent",
            // Unused copy made when the DLC is installed.
            "MajorDLCCachedBaseStructures"
        };

        // Kept by names that are not health: permanent upgrades shared by both players.
        private static readonly HashSet<string> SharedPlayerFields = new HashSet<string> { "PLAYER_HEARTS_LEVEL", "PLAYER_DAMAGE_LEVEL", "PLAYER_HEALTH_MODIFIED" };

        // Repeated values mean something in these lists. Everywhere else a value is either present or not.
        private static readonly HashSet<string> Bags = new HashSet<string>
        {
            "FollowersRecruitedInNodes", "dungeonVisitedRooms", "dungeonLocationsVisited", "Followers_Demons_Types", "CustomisedFleeceOptions",
            "KeyPiecesFromLocation", "LastDungeonSeeds", "CachePreviousRun", "enemiesEncountered", "WeaponPool", "CursePool",
            "MidasStolenGold", "GivenUpWolfFood", "SacrificeTableInventory", "BlizzardOfferingRequirements", "BlizzardOfferingsGiven",
            "Inventory", "MultipleLootToDrop", "MultipleLootToDropChance", "QueuedResources", "QueuedRefineryVariants", "QueuedMeals",
            "QueuedClothings", "AllClothing", "ReservedClothing", "MultipleFollowerIDs", "FollowersClaimedSlots"
        };

        // Numbers that count or accumulate. All other numbers name a day, level, position or stage: the latest one is right.
        private static readonly string[] CounterMarks =
        {
            "STATS_", "Total", "XP", "_COOKED", "Souls", "BlackSouls", "FollowerTokens", "AbilityPoints", "Kills", "Caught", "Collected", "Purchase",
            "GodTears", "Juice", "Count", "MealsCooked", "DrinksBrewed", "DamageDealt", "DamageReceived", "Offering", "Contributions", "Won",
            "Given", "Rescued", "performed", "itemsCleaned", "Created", "Cracked", "Hatched", "Produced", "Redeemed", "Completed", "DevotionGiven",
            "Pleasure", "KeyPieces", "DLCKey_", "playerDeaths", "Adoration", "TaxCollected", "Fuel", "Progress", "FightPit"
        };
        private static readonly string[] NotCounters = { "Day", "LastRun", "Target", "Index", "StoryProgress", "ConvoProgress", "HungerBarCount", "IllnessBarCount", "WarmthBarCount", "ID", "Max" };

        // Drift from the running simulation. A change of a whole point is visible, less is not.
        private static readonly HashSet<string> Drifting = new HashSet<string>
        {
            "CultFaith", "StaticFaith", "HungerBarCount", "IllnessBarCount", "IllnessBarDynamicMax", "WarmthBarCount", "Temperature",
            "SurvivalMode_Hunger", "SurvivalMode_Sleep", "_maxHP", "_HP", "_happiness", "_faith", "_fearLove", "_satiation", "_starvation", "_bathroom",
            "_targetBathroom", "_social", "_vomit", "_rest", "_illness", "_injured", "_exhaustion", "_drunk", "_freezing", "_overheating", "_aflame",
            "_soaking", "_dissent", "reeducation", "PrayProgress", "PoemProgress", "TimeSinceLastComplaint", "TimeSinceLastQuest"
        };

        // Only the simulating machine uses these.
        private static readonly HashSet<string> LocalFollowerFields = new HashSet<string>
        {
            "ID", "LastPosition", "SavedFollowerTaskType", "SavedFollowerTaskLocation", "SavedFollowerTaskDestination", "ReactionsAndTime", "TaskMemory"
        };
        private static readonly HashSet<string> LocalStructureFields = new HashSet<string>
        {
            "Destroyed", "DontLoadMe",
            // StructureSyncService: what stands where.
            "ID", "Type", "ToBuildType", "Location", "Position", "GridX", "GridY", "GridTilePosition", "PlacementRegionPosition", "Bounds",
            "Offset", "OffsetMax", "Direction", "Rotation"
        };

        private static readonly Dictionary<string, FieldInfo> RosterFields = new Dictionary<string, FieldInfo>();
        private static readonly Dictionary<string, RosterList> RosterKinds = new Dictionary<string, RosterList>
        {
            ["Followers"] = RosterList.Cult, ["Followers_Recruit"] = RosterList.Recruits, ["Followers_Dead"] = RosterList.Dead
        };
        private static readonly List<FieldInfo> StructureFields = new List<FieldInfo>();

        internal static readonly RecordSchema<FollowerInfo> Follower;
        internal static readonly RecordSchema<StructuresData> Structure;
        internal static readonly RecordSchema<DataManager> Cult;
        internal static readonly int CultPlainCount;
        internal static readonly uint Hash;

        // Turns IDs back into records while a list is being written.
        internal static CultStateSyncService Resolver;

        static CultSchema()
        {
            Follower = new RecordSchema<FollowerInfo>(RecordSchema<FollowerInfo>.FromFields(
                SavedFields(typeof(FollowerInfo), LocalFollowerFields), Codec, Rule));
            Structure = new RecordSchema<StructuresData>(RecordSchema<StructuresData>.FromFields(
                SavedFields(typeof(StructuresData), LocalStructureFields), Codec, Rule));

            var fields = new List<FieldInfo>();
            var rosters = new List<StateSlot<DataManager>>();
            foreach (FieldInfo field in SavedFields(typeof(DataManager), LocalCultFields))
            {
                string name = field.Name;
                if ((name.StartsWith("PLAYER_") || name.StartsWith("COOP_PLAYER_")) && !SharedPlayerFields.Contains(name)) continue;
                // Resource rooms of a crusade: every machine has its own records, see StructureSyncService.SavedLocations.
                if (field.Name.StartsWith("Dungeon_", StringComparison.Ordinal) && field.FieldType == typeof(List<StructuresData>)) continue;
                if (field.FieldType == typeof(List<StructuresData>))
                {
                    StructureFields.Add(field);
                    continue;
                }
                if (field.FieldType == typeof(List<FollowerInfo>))
                {
                    RosterFields.Add(name, field);
                    rosters.Add(new ListSlot<DataManager, int>(name, new FollowerIds(field), Codec, MergeRule.Set));
                }
                else if (field.FieldType == typeof(List<ObjectivesData>))
                {
                    RosterFields.Add(name, field);
                    rosters.Add(new ListSlot<DataManager, int>(name, new ObjectiveIds(field), Codec, MergeRule.Set));
                }
                else fields.Add(field);
            }
            // Lists of records leave after the plain values and before anything that has to be serialized to be compared.
            List<StateSlot<DataManager>> plain = RecordSchema<DataManager>.FromFields(fields.FindAll(f => IsPlain(f.FieldType)), Codec, Rule);
            rosters.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            plain.AddRange(rosters);
            CultPlainCount = plain.Count;
            plain.AddRange(RecordSchema<DataManager>.FromFields(fields.FindAll(f => !IsPlain(f.FieldType)), Codec, Rule));
            Cult = new RecordSchema<DataManager>(plain);
            Hash = unchecked((Cult.Hash * 31 + Follower.Hash) * 31 + Structure.Hash);
        }

        private static bool IsPlain(Type type)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) type = type.GetGenericArguments()[0];
            return type.IsPrimitive || type.IsEnum || type == typeof(string);
        }

        // Everything the game itself writes into a save, including saved auto-properties.
        private static List<FieldInfo> SavedFields(Type type, HashSet<string> local)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var result = new List<FieldInfo>();
            foreach (FieldInfo field in type.GetFields(all))
            {
                bool saved = field.IsDefined(typeof(KeyAttribute), true);
                string name = field.Name;
                if (!saved && name.StartsWith("<", StringComparison.Ordinal))
                {
                    PropertyInfo property = type.GetProperty(name.Substring(1, name.IndexOf('>') - 1), all);
                    saved = property != null && property.IsDefined(typeof(KeyAttribute), true);
                }
                if (saved && !field.IsInitOnly && !local.Contains(name)) result.Add(field);
            }
            return result;
        }

        private static SlotRule Rule(FieldInfo field)
        {
            string name = field.Name;
            if (Bags.Contains(name)) return new SlotRule { Merge = MergeRule.Bag };
            if (Drifting.Contains(name)) return new SlotRule { Epsilon = 1f };
            if (field.FieldType != typeof(int) && field.FieldType != typeof(float)) return default;
            foreach (string mark in NotCounters) if (name.IndexOf(mark, StringComparison.Ordinal) >= 0) return default;
            foreach (string mark in CounterMarks)
                if (name.IndexOf(mark, StringComparison.Ordinal) >= 0) return new SlotRule { Merge = MergeRule.Add };
            return default;
        }

        // ---------------- RECORD LISTS ----------------

        internal static IEnumerable<string> Rosters => RosterFields.Keys;
        internal static bool IsFollowerList(string name) => RosterFields[name].FieldType == typeof(List<FollowerInfo>);
        internal static bool TryGetRoster(string name, out RosterList list) => RosterKinds.TryGetValue(name, out list);
        internal static List<FollowerInfo> FollowerList(DataManager cult, string name) => (List<FollowerInfo>)RosterFields[name].GetValue(cult);
        internal static List<ObjectivesData> ObjectiveList(DataManager cult, string name) => (List<ObjectivesData>)RosterFields[name].GetValue(cult);

        internal static IEnumerable<int> RosterIds(DataManager cult, string name)
        {
            if (IsFollowerList(name)) { foreach (FollowerInfo info in FollowerList(cult, name)) if (info != null) yield return info.ID; }
            else foreach (ObjectivesData objective in ObjectiveList(cult, name)) if (objective != null) yield return objective.ID;
        }

        internal static IEnumerable<FollowerInfo> AllFollowers(DataManager cult)
        {
            foreach (string name in RosterFields.Keys) if (IsFollowerList(name)) foreach (FollowerInfo info in FollowerList(cult, name)) yield return info;
        }

        internal static IEnumerable<ObjectivesData> AllObjectives(DataManager cult)
        {
            foreach (string name in RosterFields.Keys) if (!IsFollowerList(name)) foreach (ObjectivesData o in ObjectiveList(cult, name)) yield return o;
        }

        private static DataManager _listsOwner;
        private static readonly List<List<StructuresData>> Lists = new List<List<StructuresData>>();

        internal static List<List<StructuresData>> StructureLists(DataManager cult)
        {
            bool same = ReferenceEquals(_listsOwner, cult) && Lists.Count > 0;
            for (int i = 0; same && i < StructureFields.Count; i++) same = ReferenceEquals(StructureFields[i].GetValue(cult), Lists[i]);
            if (same) return Lists;
            _listsOwner = cult;
            Lists.Clear();
            foreach (FieldInfo field in StructureFields) Lists.Add((List<StructuresData>)field.GetValue(cult) ?? new List<StructuresData>());
            return Lists;
        }

        private abstract class RecordIds<R> : IListAccess<DataManager, int> where R : class
        {
            private readonly AccessorOf _list;
            protected delegate List<R> AccessorOf(DataManager cult);

            protected RecordIds(FieldInfo field)
            {
                var owner = System.Linq.Expressions.Expression.Parameter(typeof(DataManager));
                _list = System.Linq.Expressions.Expression.Lambda<AccessorOf>(System.Linq.Expressions.Expression.Field(owner, field), owner).Compile();
            }

            protected abstract int IdOf(R record);
            protected abstract R Find(int id);
            protected virtual bool Accept(R record, List<R> result, List<R> before) => true;

            public int Count(DataManager cult) => _list(cult).Count;
            public int Get(DataManager cult, int index)
            {
                R record = _list(cult)[index];
                return record == null ? -1 : IdOf(record);
            }

            public void Replace(DataManager cult, List<int> ids)
            {
                List<R> list = _list(cult);
                var before = new List<R>(list);
                var result = new List<R>();
                foreach (int id in ids ?? new List<int>())
                {
                    R record = before.Find(r => r != null && IdOf(r) == id) ?? Find(id);
                    if (record != null && Accept(record, result, before)) result.Add(record);
                }
                list.Clear();
                list.AddRange(result);
            }
        }

        private sealed class FollowerIds : RecordIds<FollowerInfo>
        {
            public FollowerIds(FieldInfo field) : base(field) { }
            protected override int IdOf(FollowerInfo record) => record.ID;
            protected override FollowerInfo Find(int id) => Resolver?.FindFollower(id);
        }

        private sealed class ObjectiveIds : RecordIds<ObjectivesData>
        {
            public ObjectiveIds(FieldInfo field) : base(field) { }
            protected override int IdOf(ObjectivesData record) => record.ID;
            protected override ObjectivesData Find(int id) => Resolver?.FindObjective(id);

            // Both machines see the same event and may each start the follow-up quest. Keep the host's.
            protected override bool Accept(ObjectivesData record, List<ObjectivesData> result, List<ObjectivesData> before)
            {
                if (before.Contains(record)) return true;
                return !before.Exists(o => o != null && o.GetType() == record.GetType() && o.GroupId == record.GroupId &&
                    o.Follower == record.Follower && o.Index == record.Index && SameTask(o, record));
            }

            private static bool SameTask(ObjectivesData a, ObjectivesData b)
            {
                foreach (FieldInfo field in a.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (!Equals(field.GetValue(a), field.GetValue(b)) && (field.FieldType.IsValueType || field.FieldType == typeof(string)) &&
                        field.Name != "Count" && field.Name != "StartingAmount") return false;
                return true;
            }
        }
    }
}
