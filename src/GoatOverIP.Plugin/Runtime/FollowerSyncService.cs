using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using Data.Serialization;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.FollowerInteractionWheel;
using MessagePack;
using MMTools;
using Spine;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Non-public follower members, and follower tasks as plain values.
    internal static class FollowerNative
    {
        internal static readonly AccessTools.FieldRef<FollowerBrain, FollowerTask> CurrentTask =
            AccessTools.FieldRefAccess<FollowerBrain, FollowerTask>("_currentTask");
        internal static readonly AccessTools.FieldRef<FollowerTask, FollowerBrain> TaskBrain =
            AccessTools.FieldRefAccess<FollowerTask, FollowerBrain>("_brain");
        private static readonly AccessTools.FieldRef<FollowerTask, FollowerTaskState> TaskState =
            AccessTools.FieldRefAccess<FollowerTask, FollowerTaskState>("_state");
        internal static readonly AccessTools.FieldRef<FollowerRecruit, bool> RecruitActivating =
            AccessTools.FieldRefAccess<FollowerRecruit, bool>("Activating");
        internal static readonly AccessTools.FieldRef<interaction_FollowerInteraction, bool> LightningIncoming =
            AccessTools.FieldRefAccess<interaction_FollowerInteraction, bool>("lightningIncoming");
        internal static readonly AccessTools.FieldRef<interaction_FollowerInteraction, bool> StruckByLightning =
            AccessTools.FieldRefAccess<interaction_FollowerInteraction, bool>("struckByLightning");

        internal static readonly Func<FollowerInfo, Vector3, bool, FollowerRecruit> SpawnRecruit =
            AccessTools.MethodDelegate<Func<FollowerInfo, Vector3, bool, FollowerRecruit>>(
                AccessTools.Method(typeof(FollowerManager), "SpawnRecruit"));
        internal static readonly Action<interaction_FollowerInteraction, bool, bool, bool> CloseTalk =
            AccessTools.MethodDelegate<Action<interaction_FollowerInteraction, bool, bool, bool>>(
                AccessTools.Method(typeof(interaction_FollowerInteraction), "Close", new[] { typeof(bool), typeof(bool), typeof(bool) }));

        private static readonly Action<FollowerTask_GetAttention, string> SetTerm =
            AccessTools.MethodDelegate<Action<FollowerTask_GetAttention, string>>(
                AccessTools.PropertySetter(typeof(FollowerTask_GetAttention), nameof(FollowerTask_GetAttention.Term)));
        private static readonly AccessTools.FieldRef<FollowerTask_GetAttention, bool> CanGiveUp =
            AccessTools.FieldRefAccess<FollowerTask_GetAttention, bool>("CanGiveUp");
        private static readonly AccessTools.FieldRef<FollowerTask_FightFollower, int> FightTarget =
            AccessTools.FieldRefAccess<FollowerTask_FightFollower, int>("_otherFollowerID");
        private static readonly AccessTools.FieldRef<FollowerTask_HugFollower, FollowerBrain> HugTarget =
            AccessTools.FieldRefAccess<FollowerTask_HugFollower, FollowerBrain>("targetFollower");
        private static readonly AccessTools.FieldRef<FollowerTask_Child, StructureBrain> ChildDaycare =
            AccessTools.FieldRefAccess<FollowerTask_Child, StructureBrain>("daycare");
        private static readonly AccessTools.FieldRef<FollowerTask_ChildZombie, StructureBrain> ZombieDaycare =
            AccessTools.FieldRefAccess<FollowerTask_ChildZombie, StructureBrain>("daycare");
        private static readonly AccessTools.FieldRef<FollowerTask_Sleep, bool> PassedOut =
            AccessTools.FieldRefAccess<FollowerTask_Sleep, bool>("passedOut");
        private static readonly AccessTools.FieldRef<FollowerTask_Sleep, bool> ForcedSleep =
            AccessTools.FieldRefAccess<FollowerTask_Sleep, bool>("isForced");
        private static readonly AccessTools.FieldRef<FollowerTask_SleepBedRest, int> HealingBay =
            AccessTools.FieldRefAccess<FollowerTask_SleepBedRest, int>("overrideHealingBayID");
        private static readonly AccessTools.FieldRef<FollowerTask_Drink, int> Seat =
            AccessTools.FieldRefAccess<FollowerTask_Drink, int>("_seatPosition");
        private static readonly AccessTools.FieldRef<FollowerTask_Drink, Structures_Pub> Pub =
            AccessTools.FieldRefAccess<FollowerTask_Drink, Structures_Pub>("_pub");

        // Tasks whose structure players or other native code ask for.
        private static readonly Dictionary<Type, FieldInfo> StructureField = new Dictionary<Type, FieldInfo>
        {
            { typeof(FollowerTask_Build), AccessTools.Field(typeof(FollowerTask_Build), "_buildSiteID") },
            { typeof(FollowerTask_BuildProject), AccessTools.Field(typeof(FollowerTask_BuildProject), "_buildSiteID") },
            { typeof(FollowerTask_ClearRubble), AccessTools.Field(typeof(FollowerTask_ClearRubble), "_rubbleID") },
            { typeof(FollowerTask_CleanWaste), AccessTools.Field(typeof(FollowerTask_CleanWaste), "_wasteID") },
            { typeof(FollowerTask_ChopTrees), AccessTools.Field(typeof(FollowerTask_ChopTrees), "_treeID") },
            { typeof(FollowerTask_EatMeal), AccessTools.Field(typeof(FollowerTask_EatMeal), "_mealID") },
            { typeof(FollowerTask_Pray), AccessTools.Field(typeof(FollowerTask_Pray), "_shrineID") },
            { typeof(FollowerTask_PrayPassive), AccessTools.Field(typeof(FollowerTask_PrayPassive), "_shrineID") },
            { typeof(FollowerTask_Imprisoned), AccessTools.Field(typeof(FollowerTask_Imprisoned), "_prisonID") },
            { typeof(FollowerTask_InHealing), AccessTools.Field(typeof(FollowerTask_InHealing), "_prisonID") },
            { typeof(FollowerTask_ReactCorpse), AccessTools.Field(typeof(FollowerTask_ReactCorpse), "_corpseStructureID") }
        };

        private static readonly Dictionary<Type, string> Names = new Dictionary<Type, string>();
        private static readonly Dictionary<string, Type> Types = new Dictionary<string, Type>();

        private static string NameOf(FollowerTask task)
        {
            Type type = task.GetType();
            if (!Names.TryGetValue(type, out string name)) Names[type] = name = type.Name;
            return name;
        }

        private static Type TypeOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (Types.TryGetValue(name, out Type type)) return type;
            type = typeof(FollowerTask).Assembly.GetType(name);
            if (type != null && (type.IsAbstract || !typeof(FollowerTask).IsAssignableFrom(type))) type = null;
            return Types[name] = type;
        }

        private static int StructureOf(FollowerTask task)
        {
            if (StructureField.TryGetValue(task.GetType(), out FieldInfo field)) return (int)field.GetValue(task);
            switch (task)
            {
                case FollowerTask_Child child: return ChildDaycare(child)?.Data.ID ?? 0;
                case FollowerTask_ChildZombie zombie: return ZombieDaycare(zombie)?.Data.ID ?? 0;
                case FollowerTask_Drink drink: return Pub(drink)?.Data.ID ?? 0;
                default: return 0;
            }
        }

        internal static void Describe(FollowerTask task, ref FollowerOrder order)
        {
            order.Task = NameOf(task);
            order.TaskType = (int)task.Type;
            order.StructureId = StructureOf(task);
            switch (task)
            {
                case FollowerTask_Sleep sleep:
                    order.FlagA = PassedOut(sleep);
                    order.FlagB = ForcedSleep(sleep);
                    break;
                case FollowerTask_SleepBedRest rest: order.Number = HealingBay(rest); break;
                case FollowerTask_HugFollower hug: order.OtherId = HugTarget(hug)?.Info.ID ?? 0; break;
                case FollowerTask_FightFollower fight: order.OtherId = FightTarget(fight); break;
                case FollowerTask_Drink drink: order.Number = Seat(drink); break;
                case FollowerTask_GetAttention attention:
                    order.Number = (int)attention.ComplaintType;
                    order.Text = attention.Term;
                    order.FlagA = CanGiveUp(attention);
                    break;
            }
        }

        // Null when the host's cult offers no such task (any more).
        internal static FollowerTask Create(in FollowerOrder order, FollowerBrain brain)
        {
            StructureBrain structure = order.StructureId != 0 ? StructureManager.GetStructureByID<StructureBrain>(order.StructureId) : null;
            switch (order.Task)
            {
                case nameof(FollowerTask_Imprisoned): return structure != null ? new FollowerTask_Imprisoned(order.StructureId) : null;
                case nameof(FollowerTask_InHealing): return structure != null ? new FollowerTask_InHealing(order.StructureId) : null;
                case nameof(FollowerTask_EatMeal): return structure != null ? new FollowerTask_EatMeal(order.StructureId) : null;
                case nameof(FollowerTask_ReactCorpse): return structure != null ? new FollowerTask_ReactCorpse(order.StructureId) : null;
                case nameof(FollowerTask_DanceFirePit): return new FollowerTask_DanceFirePit(order.StructureId);
                case nameof(FollowerTask_Child):
                    return structure != null ? new FollowerTask_Child(structure) : new FollowerTask_Child(brain.Info.ID);
                case nameof(FollowerTask_ChildZombie):
                    return structure != null ? new FollowerTask_ChildZombie(structure) : new FollowerTask_ChildZombie(brain.Info.ID);
                case nameof(FollowerTask_Sleep): return new FollowerTask_Sleep(order.FlagA, order.FlagB);
                case nameof(FollowerTask_SleepBedRest): return new FollowerTask_SleepBedRest(order.Number);
                case nameof(FollowerTask_HugFollower):
                    FollowerBrain target = FollowerBrain.FindBrainByID(order.OtherId);
                    return target != null ? new FollowerTask_HugFollower(target) : null;
                case nameof(FollowerTask_FightFollower):
                    return FollowerBrain.FindBrainByID(order.OtherId) != null ? new FollowerTask_FightFollower(order.OtherId, leader: true) : null;
                case nameof(FollowerTask_GetAttention):
                    return new FollowerTask_GetAttention((Follower.ComplaintType)order.Number, order.FlagA, order.Text);
                case nameof(FollowerTask_Drink):
                    List<InventoryItem> drinks = (structure as Structures_Pub)?.FoodStorage?.Data?.Inventory;
                    return drinks != null && order.Number >= 0 && order.Number < drinks.Count
                        ? new FollowerTask_Drink(order.Number, drinks[order.Number], (Structures_Pub)structure)
                        : null;
            }

            Type type = TypeOf(order.Task);
            if (type == null) return null;
            if (type.GetConstructor(Type.EmptyTypes) != null) return (FollowerTask)Activator.CreateInstance(type);
            // Work: the player chose the job, any free place will do.
            List<FollowerTask> open = FollowerBrain.GetAllUnoccupiedTasksOfType((FollowerTaskType)order.TaskType);
            // The global list includes work in other locations. Don't send a new
            // recruit through a nonexistent exit when the chosen tree is gone.
            FollowerTask local = null;
            foreach (FollowerTask task in open)
            {
                if (task is FollowerTask_ChopTrees && task.Location != brain.Location) continue;
                if (order.StructureId != 0 && StructureOf(task) == order.StructureId) return task;
                local ??= task;
            }
            return local;
        }

        internal static void Describe(FollowerTask task, ref FollowerView view)
        {
            view.Task = NameOf(task);
            view.State = (byte)task.State;
            view.StructureId = StructureOf(task);
            if (task is FollowerTask_GetAttention attention)
            {
                view.Number = (int)attention.ComplaintType;
                view.Text = attention.Term;
                if (attention.AutoInteract) view.Flags |= FollowerViewFlags.AutoInteract;
            }
            else if (task is FollowerTask_FightFollower fight)
            {
                view.OtherId = FightTarget(fight);
                if (!fight.Interrupted) view.Flags |= FollowerViewFlags.Fighting;
            }
        }

        // The real native class, so that native type checks and casts hold, but never constructed or started: it only answers questions.
        internal static FollowerTask CreateMirror(in FollowerView view, FollowerBrain brain)
        {
            Type type = TypeOf(view.Task);
            if (type == null) return null;
            FieldInfo shrine = null;
            object shrineBrain = null;
            if (typeof(FollowerTask_Pray).IsAssignableFrom(type))
            {
                shrine = AccessTools.Field(typeof(FollowerTask_Pray), nameof(FollowerTask_Pray._shrine));
                shrineBrain = StructureManager.GetStructureByID<Structures_Shrine>(view.StructureId);
            }
            else if (type == typeof(FollowerTask_PrayPassive))
            {
                shrine = AccessTools.Field(typeof(FollowerTask_PrayPassive), nameof(FollowerTask_PrayPassive._shrine));
                shrineBrain = StructureManager.GetStructureByID<Structures_Shrine_Passive>(view.StructureId);
            }
            // The prayer progress bar reads the shrine every few frames.
            if (shrine != null && shrineBrain == null) type = typeof(FollowerTask_Idle);

            var task = (FollowerTask)FormatterServices.GetUninitializedObject(type);
            TaskBrain(task) = brain;
            TaskState(task) = (FollowerTaskState)view.State;
            if (shrineBrain != null) shrine.SetValue(task, shrineBrain);
            if (StructureField.TryGetValue(type, out FieldInfo structure)) structure.SetValue(task, view.StructureId);
            if (task is FollowerTask_GetAttention attention)
            {
                attention.ComplaintType = (Follower.ComplaintType)view.Number;
                SetTerm(attention, view.Text ?? string.Empty);
            }
            else if (task is FollowerTask_FightFollower fight)
            {
                FightTarget(fight) = view.OtherId;
            }
            return task;
        }

        private static Spine.AnimationState.TrackEntryEventDelegate RecruitEvent(FollowerRecruit recruit) =>
            (Spine.AnimationState.TrackEntryEventDelegate)Delegate.CreateDelegate(typeof(Spine.AnimationState.TrackEntryEventDelegate),
                recruit, AccessTools.Method(typeof(FollowerRecruit), "FollowerEvent"));

        // The native handler shakes the camera and dresses the follower. Only the welcoming player's machine does that.
        internal static void HearRecruitEvents(FollowerRecruit recruit, bool hear)
        {
            Spine.AnimationState animation = recruit.Follower.Spine.AnimationState;
            if (animation == null) return;
            Spine.AnimationState.TrackEntryEventDelegate handler = RecruitEvent(recruit);
            animation.Event -= handler;
            if (hear) animation.Event += handler;
        }

        internal static bool IsEgg(FollowerInfo info) => FollowerManager.PalworldIDs.Contains(info.ID) || info.FromDragonNPC ||
            (info.ID == 100006 && !DataManager.Instance.CompletedMidasFollowerQuest);
    }

    // Newcomers, follower commands and the follower objects that stand for roster entries.
    // Followers live on the host only. On the client every follower carries a passive copy of the host's task, a follower the
    // player deals with runs natively until released, and each task change the player causes is an order to the host.
    public sealed class FollowerSyncService
    {
        private const float NewcomerInterval = 0.25f;
        private const float ViewInterval = 0.2f;
        private const float PoseInterval = 0.1f;
        private const float RosterInterval = 1f;
        private const float ClaimTimeout = 4f;
        private const float AbandonedAfter = 2f;
        private const float RevealDistance = 8f;
        private const float SpotDistance = 3f;

        private static readonly FieldInfo[] RecordFields =
            typeof(FollowerInfo).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly HashSet<string> LookFields = new HashSet<string>
        {
            nameof(FollowerInfo._name), nameof(FollowerInfo.SkinName), nameof(FollowerInfo.SkinColour), nameof(FollowerInfo.SkinVariation),
            nameof(FollowerInfo.SkinCharacter), nameof(FollowerInfo.Outfit), nameof(FollowerInfo.Hat), nameof(FollowerInfo.Necklace),
            nameof(FollowerInfo.ShowingNecklace), nameof(FollowerInfo.Clothing), nameof(FollowerInfo.ClothingVariant),
            nameof(FollowerInfo.Customisation), nameof(FollowerInfo.Special), nameof(FollowerInfo.CursedState), nameof(FollowerInfo.XPLevel),
            nameof(FollowerInfo.TaxEnforcer), nameof(FollowerInfo.FaithEnforcer), nameof(FollowerInfo.NudistWinner), nameof(FollowerInfo.IsDisciple)
        };
        private static readonly HashSet<string> StateFields = new HashSet<string>
        {
            nameof(FollowerInfo._name), nameof(FollowerInfo.CursedState), nameof(FollowerInfo.Traits), nameof(FollowerInfo.Necklace),
            nameof(FollowerInfo.Customisation), "_drunk", "_exhaustion", "_injured", "_freezing"
        };

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;

        // ---- Newcomers, both machines ----
        private readonly List<FollowerRecruit> _recruits = new List<FollowerRecruit>();
        private readonly Dictionary<int, NewcomerState> _newcomers = new Dictionary<int, NewcomerState>();
        private readonly Dictionary<int, FollowerRecruit> _welcoming = new Dictionary<int, FollowerRecruit>();
        private float _nextNewcomers, _busySince;
        // ---- Newcomers, host ----
        private readonly NewcomerBook _book = new NewcomerBook();
        private readonly List<int> _waiting = new List<int>();
        private readonly Dictionary<int, byte[]> _untouched = new Dictionary<int, byte[]>();
        private readonly HashSet<int> _hatched = new HashSet<int>();
        private bool _newcomersDirty;
        // ---- Newcomers, client ----
        private bool _claimPending;
        private int _claimId;
        private float _claimExpiresAt;
        private FollowerRecruit _claimRecruit;
        private StateMachine _claimState;

        // ---- Talks, both machines ----
        private readonly HashSet<int> _talks = new HashSet<int>();
        // ---- Tasks, host ----
        private readonly FollowerLeases _leases = new FollowerLeases();
        private readonly Dictionary<int, FollowerTask> _heldTasks = new Dictionary<int, FollowerTask>();
        private readonly Dictionary<int, FollowerPose> _poses = new Dictionary<int, FollowerPose>();
        private readonly Dictionary<int, FollowerView> _sentViews = new Dictionary<int, FollowerView>();
        private readonly List<FollowerView> _changedViews = new List<FollowerView>();
        private readonly Dictionary<int, Follower> _bodies = new Dictionary<int, Follower>();
        // ---- Tasks, client ----
        private readonly HashSet<int> _holds = new HashSet<int>();
        private readonly List<FollowerOrder> _orders = new List<FollowerOrder>();
        private readonly Dictionary<int, FollowerTask> _mirrors = new Dictionary<int, FollowerTask>();
        private readonly Dictionary<int, FollowerView> _views = new Dictionary<int, FollowerView>();
        private readonly Dictionary<int, FollowerView> _shownViews = new Dictionary<int, FollowerView>();
        private readonly Dictionary<int, float> _dueViews = new Dictionary<int, float>();
        private readonly List<int> _ids = new List<int>();
        private int _replaying, _initialising;

        private float _nextViews, _nextPoses, _nextRoster;

        private bool Host => _runtime.Session.IsHost;
        private bool Client => _runtime.Session.IsClient && _runtime.Session.Phase == ConnectionPhase.InGame;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private byte LocalId => _runtime.Session.LocalPlayerId;
        private static byte ClientId => ProtocolConstants.FirstClientPlayerId;
        private string PartnerName => _runtime.Session.GetPrimaryRemote()?.Name ?? "Partner";

        // Data of the partner is being acted out, so nothing that happens now is this player's doing.
        private bool Replaying => _replaying > 0 || _runtime.CultState.IsApplying || _runtime.StructureSync.IsApplyingStructureFromNet;

        // Shared story runs natively on both machines.
        private bool StoryRunning => _runtime.CutsceneSync.IsPlaying && !_runtime.CutsceneSync.IsMirroring;

        public FollowerSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
            runtime.CultState.FollowerAdded += OnFollowerAdded;
            runtime.CultState.FollowerRemoved += OnFollowerRemoved;
            runtime.CultState.FollowerChanged += OnFollowerChanged;
        }

        // The client's player is dealing with this follower, so the host's position and animation do not apply.
        public bool DrivesLocally(int followerId) =>
            _holds.Contains(followerId) || _talks.Contains(followerId) || _welcoming.ContainsKey(followerId);

        // One player's menus and talks do not stop the other player's cult.
        internal bool KeepsCultRunning => Host && Connected && !_runtime.CutsceneSync.IsPlaying && !MMTransition.IsPlaying &&
            PlayerFarming.Location != FollowerLocation.Church;

        // ---------------- LIFECYCLE ----------------

        // Every frame while both players are in game.
        // Recruits this player has been told about. Null until the ones who were there before are known.
        private HashSet<int> _announced;

        /// <summary>Native code told this player, about one recruit or about everybody who waits now.</summary>
        internal void RecruitAnnounced(FollowerInfo recruit)
        {
            if (_announced == null) return;
            if (recruit != null) _announced.Add(recruit.ID);
            else foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit) if (info != null) _announced.Add(info.ID);
        }

        private void AnnounceRecruits()
        {
            if (!Connected) return;
            bool first = _announced == null;
            if (first) _announced = new HashSet<int>();
            foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
                if (info != null && _announced.Add(info.ID) && !first) NotificationCentreScreen.Play(NotificationCentre.NotificationType.NewRecruit);
        }

        public void Tick()
        {
            if (DataManager.Instance == null) return;
            float now = Time.unscaledTime;
            if (!PlayerFree()) _busySince = now;

            if (now >= _nextNewcomers)
            {
                _nextNewcomers = now + NewcomerInterval;
                TickNewcomers();
                AnnounceRecruits();
            }
            if (_talks.Count > 0 && now - _busySince > AbandonedAfter)
            {
                foreach (int id in new List<int>(_talks)) EndTalk(id);
            }

            TurnWalkers();
            if (Host)
            {
                EndOvertakenHolds();
                MoveHeldBodies();
                if (now >= _nextViews)
                {
                    _nextViews = now + ViewInterval;
                    SendViews();
                }
            }
            else
            {
                FindLostHolds();
                LetGoForCeremony();
                SendOrders();
                ShowDueViews(now);
                TurnBodies();
                if (now >= _nextPoses)
                {
                    _nextPoses = now + PoseInterval;
                    SendPoses();
                }
            }

            if (now >= _nextRoster)
            {
                _nextRoster = now + RosterInterval;
                if (!Host)
                {
                    ReconcileBodies();
                    foreach (KeyValuePair<int, FollowerView> view in _shownViews) ShowIcons(FindBody(view.Key), view.Value);
                    RefreshWarnings();
                }
                RefreshQuestIcons();
            }
        }

        // Every packet of type PacketType.FollowerSync, from either side.
        public void Handle(NetReader r)
        {
            var message = (FollowerMessage)r.ReadByte();
            if (!Connected || !FollowerPackets.IsForRole(message, Host))
            {
                _log.Warn($"[FOLLOWER] Ignored {message}.");
                return;
            }
            switch (message)
            {
                case FollowerMessage.Newcomers:
                    ShowNewcomers(FollowerPackets.ReadList(r, NewcomerState.ReadFrom));
                    break;
                case FollowerMessage.ClaimResult:
                    ReceiveClaimResult(r.ReadInt32(), (NewcomerOutcome)r.ReadByte());
                    break;
                case FollowerMessage.Views:
                    foreach (FollowerView view in FollowerPackets.ReadList(r, FollowerView.ReadFrom))
                    {
                        _views[view.FollowerId] = view;
                        _dueViews[view.FollowerId] = 0f;
                    }
                    break;
                case FollowerMessage.Bubble:
                    ShowBubble(r.ReadInt32(), (WorshipperBubble.SPEECH_TYPE)r.ReadByte(), r.ReadSingle());
                    break;
                case FollowerMessage.Claim:
                    HostClaim(r.ReadInt32());
                    break;
                case FollowerMessage.Finishing:
                    HostFinishing(r.ReadInt32());
                    break;
                case FollowerMessage.Commit:
                    HostCommit(r.ReadInt32());
                    break;
                case FollowerMessage.Release:
                    HostRelease(r.ReadInt32());
                    break;
                case FollowerMessage.ReleaseAll:
                    ReleaseClient();
                    break;
                case FollowerMessage.Orders:
                    foreach (FollowerOrder order in FollowerPackets.ReadList(r, FollowerOrder.ReadFrom))
                    {
                        // One impossible order must not lose the others, or a follower would stay frozen.
                        try { CarryOut(order); }
                        catch (Exception ex) { _log.Error($"[FOLLOWER] {order.Kind} {order.Task} for {order.FollowerId}: {ex}"); }
                    }
                    break;
                case FollowerMessage.Poses:
                    foreach (FollowerPose pose in FollowerPackets.ReadList(r, FollowerPose.ReadFrom))
                        if (_leases.Has(pose.FollowerId, ClientId, FollowerLease.Hold)) _poses[pose.FollowerId] = pose;
                    break;
            }
        }

        // Host only: the partner just joined or asked for a full refresh.
        public void Resync()
        {
            _sentViews.Clear();
            _newcomersDirty = true;
            _nextNewcomers = _nextViews = 0f;
        }

        // A single-mode scene load replaced every scene object.
        public void LeaveScene()
        {
            if (Host)
            {
                _newcomersDirty |= _book.ReleaseAll(LocalId).Count > 0;
                // The partner may still be talking to somebody in the cult this player just left.
                _leases.ReleaseAll(LocalId);
                _sentViews.Clear();
            }
            else if (Connected && (_welcoming.Count > 0 || _claimPending || _holds.Count > 0 || _talks.Count > 0))
            {
                _send(FollowerPackets.Begin(FollowerMessage.ReleaseAll).ToArray(), DeliveryMode.ReliableOrdered);
            }
            ForgetScene();
            // The same followers are about to get new bodies.
            foreach (int id in _views.Keys) _dueViews[id] = 0f;
        }

        // Disconnected.
        public void Reset()
        {
            if (Host) ReleaseClient();
            _announced = null;
            ForgetScene();
            _book.Clear();
            _untouched.Clear();
            _hatched.Clear();
            _newcomers.Clear();
            _leases.Clear();
            _heldTasks.Clear();
            _poses.Clear();
            _sentViews.Clear();
            _views.Clear();
            _dueViews.Clear();
            _newcomersDirty = false;
        }

        private void ForgetScene()
        {
            foreach (int id in new List<int>(_mirrors.Keys))
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (brain != null) DropMirror(brain);
            }
            _welcoming.Clear();
            _claimPending = false;
            _claimRecruit = null;
            _claimState = null;
            _talks.Clear();
            _holds.Clear();
            _orders.Clear();
            _mirrors.Clear();
            _shownViews.Clear();
            _bodies.Clear();
        }

        internal bool PlayerFree()
        {
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            return local != null && local.state != null && !local.GoToAndStopping && !LetterBox.IsPlaying &&
                (!MMConversation.isPlaying || MMConversation.isBark) && UIMenuBase.ActiveMenus.Count == 0 &&
                (local.state.CURRENT_STATE == StateMachine.State.Idle || local.state.CURRENT_STATE == StateMachine.State.Moving);
        }

        // ---------------- NEWCOMERS ----------------

        private static bool IsWaiting(FollowerInfo info) => info != null && Contains(DataManager.Instance.Followers_Recruit, info.ID);

        private static bool Contains(List<FollowerInfo> list, int id)
        {
            foreach (FollowerInfo info in list)
                if (info != null && info.ID == id) return true;
            return false;
        }

        private static FollowerInfo InfoOf(FollowerRecruit recruit) =>
            recruit != null && recruit.Follower != null ? recruit.Follower.Brain?._directInfoAccess : null;

        // Waits at the arrival spot. Hatched children and ritual subjects use the same component elsewhere.
        private static bool AtArrival(FollowerRecruit recruit) => recruit.PlaySpawnAnim && recruit.RecruitOnComplete && IsWaiting(InfoOf(recruit));

        private FollowerRecruit FindRecruit(int id)
        {
            foreach (FollowerRecruit recruit in _recruits)
                if (InfoOf(recruit)?.ID == id) return recruit;
            return null;
        }

        private bool TakenByPartner(int id) =>
            Connected && _newcomers.TryGetValue(id, out NewcomerState state) && state.Owner != NewcomerState.Free && state.Owner != LocalId;

        internal void OnRecruitEnabled(FollowerRecruit recruit)
        {
            _recruits.RemoveAll(known => known == null);
            if (!_recruits.Contains(recruit)) _recruits.Add(recruit);
        }

        internal bool AnyRecruitExcept(FollowerRecruit gone)
        {
            foreach (FollowerRecruit recruit in _recruits)
                if (recruit != null && recruit != gone && recruit.isActiveAndEnabled) return true;
            return false;
        }

        internal bool IsBusy(FollowerRecruit recruit)
        {
            FollowerInfo info = InfoOf(recruit);
            return info != null && TakenByPartner(info.ID);
        }

        private void TickNewcomers()
        {
            _recruits.RemoveAll(recruit => recruit == null);
            if (Host) ObserveWaiting();

            bool atHome = PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying && BiomeBaseManager.Instance != null &&
                LocationManager.GetLocationState(FollowerLocation.Base) == LocationState.Active;
            for (int i = _recruits.Count - 1; i >= 0; i--)
            {
                FollowerRecruit recruit = _recruits[i];
                FollowerInfo info = InfoOf(recruit);
                if (info == null || !recruit.RecruitOnComplete || IsWaiting(info) || _welcoming.ContainsKey(info.ID)) continue;
                if (!Contains(DataManager.Instance.Followers, info.ID)) Despawn(recruit, info);
                else if (FindBody(info.ID) == null) Join(recruit, info);
            }
            if (atHome && DataManager.Instance.InTutorial && (BiomeBaseManager.Instance.SpawnExistingRecruits || PartnerAtArrival()))
            {
                int before;
                do
                {
                    before = _recruits.Count;
                    SpawnNewcomer(BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position);
                }
                while (_recruits.Count > before);
            }

            float now = Time.unscaledTime;
            if (_claimPending && now > _claimExpiresAt)
            {
                _claimPending = false;
                _send(FollowerPackets.ForFollower(FollowerMessage.Release, _claimId), DeliveryMode.ReliableOrdered);
            }
            if (_welcoming.Count == 0) return;
            foreach (KeyValuePair<int, FollowerRecruit> pair in new List<KeyValuePair<int, FollowerRecruit>>(_welcoming))
                if (pair.Value == null || now - _busySince > AbandonedAfter) Abandon(pair.Key, pair.Value);
        }

        private bool PartnerAtArrival()
        {
            PlayerFarming partner = _runtime.RemotePlayers.RemotePlayer;
            return partner != null && _runtime.Session.GetPrimaryRemote()?.Location == (int)FollowerLocation.Base &&
                Vector3.Distance(partner.transform.position, BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position) < RevealDistance;
        }

        // Vanilla only ever shows the first of the queue. Each player gets one to welcome.
        // Returns the newcomer that just arrived, or else one that already stands there.
        internal FollowerRecruit SpawnNewcomer(Vector3 position)
        {
            FollowerRecruit shown = null;
            int standing = 0;
            bool hatching = false;
            foreach (FollowerRecruit recruit in _recruits)
            {
                if (recruit == null || !AtArrival(recruit)) continue;
                standing++;
                hatching |= FollowerNative.IsEgg(InfoOf(recruit));
                if (shown == null || !recruit.triggered) shown = recruit;
            }
            if (standing >= (Connected ? 2 : 1)) return shown;
            foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
            {
                if (info == null || FindRecruit(info.ID) != null) continue;
                if (Connected && _newcomers.TryGetValue(info.ID, out NewcomerState state) && state.Owner != NewcomerState.Free) continue;
                // These turn into an egg by themselves. The host lays it and the client receives the structure.
                if (FollowerNative.IsEgg(info) && (Client || hatching)) continue;
                info.Location = FollowerLocation.Base;
                return FollowerNative.SpawnRecruit(info, position, false);
            }
            return shown;
        }

        // Before every native SpawnRecruit. False when that newcomer already stands there.
        internal bool BeforeSpawnRecruit(FollowerInfo info, ref Vector3 position, out FollowerRecruit existing)
        {
            existing = info != null ? FindRecruit(info.ID) : null;
            if (existing != null) return false;
            BiomeBaseManager home = BiomeBaseManager.Instance;
            if (home == null || home.RecruitSpawnLocation == null ||
                Vector3.Distance(position, home.RecruitSpawnLocation.transform.position) > 0.5f) return true;
            foreach (FollowerRecruit recruit in _recruits)
            {
                if (recruit == null || !AtArrival(recruit) || Vector3.Distance(recruit.transform.position, position) > SpotDistance / 2f) continue;
                Vector3 beside = position + Vector3.right * SpotDistance;
                if (!home.IsPointValid(beside)) beside = position + Vector3.left * SpotDistance;
                if (!home.IsPointValid(beside))
                {
                    Vector2 valid = home.GetClosestValidPoint(beside);
                    beside = new Vector3(valid.x, valid.y, position.z);
                }
                position = beside;
                break;
            }
            return true;
        }

        // Native callers look for any FollowerRecruit in the scene and mean the one that just arrived.
        internal bool BeforeAnimateIn(FollowerRecruit recruit)
        {
            if (!recruit.triggered) return true;
            foreach (FollowerRecruit other in _recruits)
            {
                if (other == null || other.triggered || !AtArrival(other)) continue;
                other.ManualTriggerAnimateIn();
                break;
            }
            return false;
        }

        // The native egg removes the first entry of the queue two seconds later, so it has to be the first.
        internal bool BeforeSpawnAnim(FollowerRecruit recruit)
        {
            FollowerInfo info = InfoOf(recruit);
            if (!recruit.PlaySpawnAnim || info == null || !FollowerNative.IsEgg(info)) return true;
            if (Client) return false;
            List<FollowerInfo> queue = DataManager.Instance.Followers_Recruit;
            if (queue.Remove(info)) queue.Insert(0, info);
            return true;
        }

        // Welcomed by the player who caused them, without waiting at the arrival spot: hatched children.
        internal void OnRecruitStarted(FollowerRecruit recruit)
        {
            if (!recruit.PlaySpawnAnim) ClaimAtOnce(recruit);
        }

        internal void BeforeDoRecruit(FollowerRecruit recruit)
        {
            ClaimAtOnce(recruit);
            KeepActor();
        }

        private void ClaimAtOnce(FollowerRecruit recruit)
        {
            FollowerInfo info = InfoOf(recruit);
            if (!Connected || !IsWaiting(info) || _welcoming.ContainsKey(info.ID)) return;
            if (Host)
            {
                ObserveWaiting();
                if (_book.Claim(info.ID, LocalId) != NewcomerOutcome.Granted) return;
                _newcomersDirty = true;
                PublishNewcomers();
            }
            else
            {
                _runtime.CultState.Flush();
                _send(FollowerPackets.ForFollower(FollowerMessage.Claim, info.ID), DeliveryMode.ReliableOrdered);
            }
            _welcoming[info.ID] = recruit;
            _busySince = Time.unscaledTime;
        }

        // False stops the native welcome until the host has granted it.
        internal bool BeforeWelcome(FollowerRecruit recruit, StateMachine state)
        {
            FollowerInfo info = InfoOf(recruit);
            if (!Connected || !IsWaiting(info)) return true;
            if (_welcoming.ContainsKey(info.ID))
            {
                KeepActor();
                return true;
            }
            if (Host)
            {
                ObserveWaiting();
                NewcomerOutcome outcome = _book.Claim(info.ID, LocalId);
                if (outcome != NewcomerOutcome.Granted)
                {
                    Refused(outcome);
                    return false;
                }
                _welcoming[info.ID] = recruit;
                _busySince = Time.unscaledTime;
                _newcomersDirty = true;
                PublishNewcomers();
                KeepActor();
                return true;
            }
            if (_claimPending) return false;
            _claimPending = true;
            _claimId = info.ID;
            _claimRecruit = recruit;
            _claimState = state;
            _claimExpiresAt = Time.unscaledTime + ClaimTimeout;
            _runtime.CultState.Flush();
            _send(FollowerPackets.ForFollower(FollowerMessage.Claim, info.ID), DeliveryMode.ReliableOrdered);
            return false;
        }

        private void Refused(NewcomerOutcome outcome)
        {
            if (outcome == NewcomerOutcome.Busy) _runtime.ShowToast($"{PartnerName} is already welcoming this newcomer.");
        }

        private void ReceiveClaimResult(int id, NewcomerOutcome outcome)
        {
            if (_welcoming.ContainsKey(id))
            {
                if (outcome != NewcomerOutcome.Granted) _log.Warn($"[FOLLOWER] The host refused newcomer {id}: {outcome}.");
                return;
            }
            FollowerRecruit recruit = _claimRecruit;
            StateMachine state = _claimState;
            bool expected = _claimPending && _claimId == id;
            if (expected)
            {
                _claimPending = false;
                _claimRecruit = null;
                _claimState = null;
            }
            if (outcome != NewcomerOutcome.Granted)
            {
                if (expected) Refused(outcome);
                return;
            }
            if (!expected || recruit == null || state == null || !PlayerFree())
            {
                _send(FollowerPackets.ForFollower(FollowerMessage.Release, id), DeliveryMode.ReliableOrdered);
                return;
            }
            _welcoming[id] = recruit;
            _busySince = Time.unscaledTime;
            recruit.OnInteract(state);
        }

        // Native welcome code asks PlayerFarming.Instance where it means the player who started it.
        internal void KeepActor()
        {
            if (!Connected || _welcoming.Count == 0) return;
            PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
            if (local != null && PlayerFarming.Instance != local) PlayerFarming.Instance = local;
        }

        // Name and looks are confirmed; the native welcome animation starts.
        internal void OnWelcomeConfirmed(FollowerRecruit recruit)
        {
            FollowerInfo info = InfoOf(recruit);
            if (!Connected || info == null || !_welcoming.ContainsKey(info.ID)) return;
            if (Host)
            {
                if (!_book.Finish(info.ID, LocalId)) return;
                _runtime.CultState.Flush();
                _newcomersDirty = true;
                PublishNewcomers();
                return;
            }
            _runtime.CultState.Flush();
            _send(FollowerPackets.ForFollower(FollowerMessage.Finishing, info.ID), DeliveryMode.ReliableOrdered);
        }

        // Right after the native code moved the newcomer into the cult.
        internal void OnRecruited(FollowerRecruit recruit)
        {
            FollowerInfo info = InfoOf(recruit);
            if (info == null || !_welcoming.Remove(info.ID) || !Connected) return;
            _runtime.CultState.Flush();
            if (!Host)
            {
                _send(FollowerPackets.ForFollower(FollowerMessage.Commit, info.ID), DeliveryMode.ReliableOrdered);
                return;
            }
            _book.Commit(info.ID, LocalId);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void Abandon(int id, FollowerRecruit recruit)
        {
            _welcoming.Remove(id);
            if (recruit != null) FollowerNative.RecruitActivating(recruit) = false;
            if (!Host)
            {
                _runtime.CultState.Flush();
                _send(FollowerPackets.ForFollower(FollowerMessage.Release, id), DeliveryMode.ReliableOrdered);
                return;
            }
            if (!_book.Release(id, LocalId)) return;
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void HostClaim(int id)
        {
            // Newcomers in an egg never wait at the client's arrival spot, so the client has just hatched this one.
            foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
                if (info != null && info.ID == id && FollowerNative.IsEgg(info)) _hatched.Add(id);
            ObserveWaiting();
            NewcomerOutcome outcome = _book.Claim(id, ClientId);
            if (outcome == NewcomerOutcome.Granted && !_untouched.ContainsKey(id))
            {
                // The menu edits the newcomer directly. If the partner vanishes halfway, they wait again as they came.
                foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
                    if (info != null && info.ID == id) _untouched[id] = MessagePackSerializer.Serialize(info, MPSerialization.options);
            }
            _send(FollowerPackets.ClaimResult(id, outcome), DeliveryMode.ReliableOrdered);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void HostFinishing(int id)
        {
            if (!_book.Finish(id, ClientId)) return;
            // Clothes and necklaces have been paid for: from here on the newcomer keeps them, whatever happens.
            _untouched.Remove(id);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void HostCommit(int id)
        {
            if (!_book.Commit(id, ClientId))
            {
                _log.Warn($"[FOLLOWER] Ignored a late welcome of newcomer {id}.");
                return;
            }
            _untouched.Remove(id);
            _hatched.Remove(id);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void HostRelease(int id)
        {
            if (!_book.Release(id, ClientId)) return;
            RestoreNewcomer(id);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        private void RestoreNewcomer(int id)
        {
            _hatched.Remove(id);
            if (!_untouched.TryGetValue(id, out byte[] record)) return;
            _untouched.Remove(id);
            foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
            {
                if (info == null || info.ID != id) continue;
                FollowerInfo original = MessagePackSerializer.Deserialize<FollowerInfo>(record, MPSerialization.options);
                foreach (FieldInfo field in RecordFields) field.SetValue(info, field.GetValue(original));
                _log.Info($"[FOLLOWER] Newcomer {id} waits again.");
                return;
            }
        }

        private void ObserveWaiting()
        {
            _waiting.Clear();
            foreach (FollowerInfo info in DataManager.Instance.Followers_Recruit)
            {
                if (info == null) continue;
                if (!FollowerNative.IsEgg(info) || _hatched.Contains(info.ID) || FindRecruit(info.ID)?.PlaySpawnAnim == false) _waiting.Add(info.ID);
            }
            if (_book.Observe(_waiting)) _newcomersDirty = true;
            PublishNewcomers();
        }

        private void PublishNewcomers()
        {
            if (!_newcomersDirty) return;
            _newcomersDirty = false;
            List<NewcomerState> states = _book.Snapshot();
            if (Connected) _send(FollowerPackets.List(FollowerMessage.Newcomers, states, (state, w) => state.Write(w)), DeliveryMode.ReliableOrdered);
            ShowNewcomers(states);
        }

        private void ShowNewcomers(List<NewcomerState> states)
        {
            var before = new Dictionary<int, NewcomerState>(_newcomers);
            _newcomers.Clear();
            foreach (NewcomerState state in states) _newcomers[state.Id] = state;
            foreach (NewcomerState state in states)
            {
                FollowerRecruit recruit = FindRecruit(state.Id);
                if (recruit == null || !recruit.triggered || !AtArrival(recruit)) continue;
                bool wasTaken = before.TryGetValue(state.Id, out NewcomerState old) && old.Owner != NewcomerState.Free && old.Owner != LocalId;
                bool taken = state.Owner != NewcomerState.Free && state.Owner != LocalId;
                Follower body = recruit.Follower;
                if (taken && !wasTaken)
                {
                    FollowerNative.HearRecruitEvents(recruit, false);
                    body.SetBodyAnimation("Indoctrinate/indoctrinate-start", loop: false);
                    body.AddBodyAnimation("Indoctrinate/indoctrinate-loop", loop: true, 0f);
                }
                if (taken && state.Finishing && !(wasTaken && old.Finishing))
                {
                    body.UpdateOutfit();
                    body.SetBodyAnimation("Indoctrinate/indoctrinate-finish", loop: false);
                    body.AddBodyAnimation("idle", loop: true, 0f);
                }
                if (!taken && wasTaken)
                {
                    FollowerNative.HearRecruitEvents(recruit, true);
                    body.UpdateOutfit();
                    body.SetBodyAnimation("pray", loop: true);
                }
                recruit.HasChanged = true;
            }
        }

        private void Despawn(FollowerRecruit recruit, FollowerInfo info)
        {
            _recruits.Remove(recruit);
            FollowerBrain brain = FollowerBrain.FindBrainByID(info.ID);
            _replaying++;
            try
            {
                if (brain != null)
                {
                    brain.Cleanup();
                    FollowerBrain.RemoveBrain(info.ID, isReset: true);
                }
            }
            finally
            {
                _replaying--;
            }
            UnityEngine.Object.Destroy(recruit.gameObject);
        }

        // The partner welcomed this newcomer: the waiting object here becomes the finished follower, as in RecruitFollower.
        private void Join(FollowerRecruit recruit, FollowerInfo info)
        {
            _recruits.Remove(recruit);
            _welcoming.Remove(info.ID);
            Follower body = recruit.Follower;
            FollowerBrain brain = body.Brain;
            FollowerNative.HearRecruitEvents(recruit, false);
            body.Spine.gameObject.SetActive(true);
            body.Spine.AnimationState.TimeScale = 1f;
            _replaying++;
            try
            {
                brain.FollowingPlayer = false;
                brain.DesiredLocation = info.Location;
                List<Follower> neighbours = FollowerManager.FollowersAtLocation(info.Location);
                if (!neighbours.Contains(body)) neighbours.Add(body);
                LocationState place = LocationManager.GetLocationState(info.Location);
                if (place == LocationState.Active || place == LocationState.Loading) body.Resume();
                else FollowerManager.SimFollowersAtLocation(info.Location).Add(new SimFollower(brain));
                brain.CompleteCurrentTask();
            }
            finally
            {
                _replaying--;
            }
            body.Spine.transform.localScale = Vector3.one;
            body.SimpleAnimator?.ResetAnimationsToDefaults();
            body.UpdateOutfit();
            body.ShowAllFollowerIcons();
            if (recruit.FollowerInteraction != null) recruit.FollowerInteraction.enabled = true;
            if (recruit.TryGetComponent(out SkeletonAnimationLODManager detail)) detail.DisableLODManager(state: false);
            UnityEngine.Object.Destroy(recruit);
            if (_views.ContainsKey(info.ID)) _dueViews[info.ID] = 0f;
            _log.Info($"[FOLLOWER] Newcomer {info.ID} joined through the partner.");
        }

        // ---------------- BODIES FOLLOW THE ROSTER ----------------

        private void OnFollowerAdded(RosterList list, FollowerInfo info)
        {
            // Whoever caused the change says in the next message what they are doing with the newcomer.
            if (list == RosterList.Recruits) _nextNewcomers = Time.unscaledTime + NewcomerInterval;
            if (list != RosterList.Cult || info == null) return;
            if (FindBody(info.ID) == null)
            {
                FollowerRecruit recruit = FindRecruit(info.ID);
                if (recruit != null) Join(recruit, info);
                else Spawn(info);
            }
            FollowerManager.OnFollowerAdded?.Invoke(info.ID);
        }

        private void OnFollowerRemoved(RosterList list, FollowerInfo info)
        {
            if (list == RosterList.Recruits) _nextNewcomers = Time.unscaledTime + NewcomerInterval;
            if (list != RosterList.Cult || info == null || Contains(DataManager.Instance.Followers, info.ID)) return;
            int id = info.ID;
            Follower body = FindBody(id);
            FollowerBrain brain = FollowerBrain.FindBrainByID(id);
            if (body != null && _talks.Contains(id)) LetPlayerGo(body);
            _replaying++;
            try
            {
                if (brain != null) DropMirror(brain);
                FollowerManager.DestroyPausedFollowerByID(id);
                FollowerManager.RetireSimFollowerByID(id);
                if (brain != null)
                {
                    brain.Cleanup();
                    // The records of widows, prisons and missionaries come from the partner. Only the brain has to go.
                    FollowerBrain.RemoveBrain(id, isReset: true);
                }
                FollowerManager.OnFollowerRemoved?.Invoke(id);
            }
            finally
            {
                _replaying--;
            }
            if (body != null)
            {
                BiomeConstants.Instance?.EmitSmokeInteractionVFX(body.transform.position, Vector3.one);
                UnityEngine.Object.Destroy(body.gameObject);
            }
            Forget(id);
        }

        private void Forget(int id)
        {
            _talks.Remove(id);
            _holds.Remove(id);
            _mirrors.Remove(id);
            _views.Remove(id);
            _shownViews.Remove(id);
            _dueViews.Remove(id);
            _sentViews.Remove(id);
            _leases.Forget(id);
            _heldTasks.Remove(id);
            _poses.Remove(id);
        }

        // The follower this player is talking to no longer exists.
        private void LetPlayerGo(Follower body)
        {
            for (int i = UIMenuBase.ActiveMenus.Count - 1; i >= 0; i--)
                if (UIMenuBase.ActiveMenus[i] is UIFollowerInteractionWheelOverlayController wheel) wheel.Hide(immediate: true);
            if (MMConversation.isPlaying && !MMConversation.isBark && MMConversation.mmConversation != null) MMConversation.mmConversation.Close();
            if (body.Interaction_FollowerInteraction != null) FollowerNative.CloseTalk(body.Interaction_FollowerInteraction, false, true, false);
        }

        private void OnFollowerChanged(FollowerInfo info, HashSet<string> fields)
        {
            if (info == null) return;
            if (fields.Contains(nameof(FollowerInfo.Location))) _nextRoster = 0f;
            Follower body = FindBody(info.ID);
            if (body == null) body = FindRecruit(info.ID)?.Follower;
            FollowerBrain brain = body != null ? body.Brain : FollowerBrain.FindBrainByID(info.ID);
            if (brain == null) return;

            if (fields.Overlaps(StateFields) && !DrivesLocally(info.ID)) brain.CheckChangeState();
            if (fields.Overlaps(AilmentFields)) ShowAilments(brain);
            // The host's follower reacts to what the partner's player did to them.
            if (Host && fields.Contains(nameof(FollowerInfo.CursedState))) brain.CheckChangeTask();
            if (body == null || body.Spine == null || !fields.Overlaps(LookFields)) return;

            if (fields.Contains(nameof(FollowerInfo.CursedState)) && info.CursedState != Thought.Child &&
                Mathf.Approximately(body.Spine.transform.localScale.x, 0.75f)) body.Spine.transform.localScale = Vector3.one;
            body.UpdateOutfit();
            body.SetEmotionAnimation();
            if (info.DLCPets != null)
                for (int i = body.DLCFollowerPets.Count; i < info.DLCPets.Count; i++) body.CreatePet(info.DLCPets[i], body.transform.position);
        }

        // At the top of the screen: who is hurt, ill, hungry and so on. The game counts them when it happens, which is not here.
        private static readonly HashSet<string> AilmentFields = new HashSet<string>
        {
            nameof(FollowerInfo.CursedState), "_injured", "_illness", "_starvation", "_exhaustion", "_drunk", "_freezing"
        };
        private static readonly string[] Ailments =
        {
            "StarvingFollowerData", "SickFollowerData", "ExhaustedFollowerData", "DrunkFollowerData", "DissentingFollowerData", "InjuredFollowerData", "FreezingFollowerData"
        };

        // Client: the bubbles over the followers look at how somebody is only when the game says that it changed, which it does not say here.
        private static readonly Dictionary<Type, MethodInfo> Warnings = new Dictionary<Type, MethodInfo>();
        private static void RefreshWarnings()
        {
            foreach (Follower body in Follower.Followers)
            {
                if (body == null || body.Brain?.Info == null || body.Brain.Stats == null || body.FollowerWarningIcons == null || !body.FollowerWarningIcons.activeInHierarchy) continue;
                foreach (MonoBehaviour part in body.FollowerWarningIcons.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (part == null) continue;
                    Type type = part.GetType();
                    if (!Warnings.TryGetValue(type, out MethodInfo look))
                        Warnings[type] = look = type.Name.StartsWith("Follower", StringComparison.Ordinal) && type.Name.EndsWith("Warning", StringComparison.Ordinal)
                            ? AccessTools.Method(type, "ToggleWarning", new[] { typeof(int), typeof(FollowerStatState), typeof(FollowerStatState) }) : null;
                    look?.Invoke(part, new object[] { body.Brain.Info.ID, default(FollowerStatState), default(FollowerStatState) });
                }
            }
        }

        private void ShowAilments(FollowerBrain brain)
        {
            UIDynamicNotificationCenter icons = UIDynamicNotificationCenter.Instance;
            if (icons == null) return;
            foreach (string ailment in Ailments)
            {
                object who = AccessTools.Field(typeof(UIDynamicNotificationCenter), ailment).GetValue(null);
                if (who == null) return; // It counts everybody when it starts.
                AccessTools.Method(who.GetType(), "UpdateFollowers").Invoke(who, null);
            }
            AccessTools.Method(typeof(UIDynamicNotificationCenter), "CheckNewBrain").Invoke(icons, new object[] { brain });
        }

        // Every location keeps its own list, and natively destroyed bodies may linger in it.
        private static Follower FindBody(int id)
        {
            foreach (List<Follower> list in FollowerManager.Followers.Values)
            {
                if (list == null) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] == null) list.RemoveAt(i);
                    else if (list[i].Brain?.Info != null && list[i].Brain.Info.ID == id) return list[i];
                }
            }
            return null;
        }

        private void Spawn(FollowerInfo info)
        {
            _replaying++;
            try
            {
                FollowerBrain brain = FollowerBrain.GetOrCreateBrain(info);
                brain.DesiredLocation = info.Location;
                if (!LocationManager.LocationManagers.TryGetValue(info.Location, out LocationManager place) || place == null)
                {
                    if (FollowerManager.FindSimFollowerByID(info.ID) == null)
                        FollowerManager.SimFollowersAtLocation(info.Location).Add(new SimFollower(brain));
                    return;
                }
                // Still loading: its own SpawnFollowers brings everybody on the roster.
                if (!place.FollowersSpawned) return;
                Vector3 position = info.LastPosition;
                if (position == Vector3.zero && BiomeBaseManager.Instance != null)
                    position = BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position;
                brain.LastPosition = position;
                Follower body = place.SpawnFollower(brain, position);
                place.AddFollower(body);
                body.EnsureWithinBounds();
                BiomeConstants.Instance?.EmitSmokeInteractionVFX(body.transform.position, Vector3.one);
                if (_views.ContainsKey(info.ID)) _dueViews[info.ID] = 0f;
            }
            finally
            {
                _replaying--;
            }
        }

        // Client: the host's simulation moves followers between places. Vanilla does that inside TimeManager.Simulate.
        private void ReconcileBodies()
        {
            if (MMTransition.IsPlaying) return;
            foreach (List<SimFollower> list in FollowerManager.SimFollowers.Values) list?.RemoveAll(sim => sim.Retired);
            foreach (FollowerInfo info in DataManager.Instance.Followers.ToArray())
            {
                if (info == null || info.Location == FollowerLocation.None || DrivesLocally(info.ID) ||
                    _runtime.SplitLocationSync.OwnsFollower(info.ID)) continue;
                bool exists = LocationManager.LocationManagers.TryGetValue(info.Location, out LocationManager place) && place != null;
                if (exists && !place.FollowersSpawned) continue;
                Follower body = FindBody(info.ID);
                if (body == null)
                {
                    // Newcomers become followers through their own object.
                    if (FindRecruit(info.ID) != null || (!exists && FollowerManager.FindSimFollowerByID(info.ID) != null)) continue;
                    using (_runtime.CultState.Quiet()) Spawn(info);
                    continue;
                }
                List<Follower> neighbours = FollowerManager.FollowersAtLocation(info.Location);
                if (exists && neighbours.Contains(body)) continue;

                _replaying++;
                try
                {
                    foreach (List<Follower> list in FollowerManager.Followers.Values) list?.Remove(body);
                    body.Brain.DesiredLocation = info.Location;
                    if (exists)
                    {
                        place.AddFollower(body);
                        continue;
                    }
                    if (FollowerManager.FindSimFollowerByID(info.ID) == null)
                        FollowerManager.SimFollowersAtLocation(info.Location).Add(new SimFollower(body.Brain));
                    BiomeConstants.Instance?.EmitSmokeInteractionVFX(body.transform.position, Vector3.one);
                    UnityEngine.Object.Destroy(body.gameObject);
                }
                finally
                {
                    _replaying--;
                }
            }
        }

        // Vanilla switches the icon on the machine where the quest was finished or handed in.
        private void RefreshQuestIcons()
        {
            foreach (Follower body in Follower.Followers)
            {
                if (body == null || body.CompletedQuestIcon == null || body.Brain?.Info == null || body.Brain.Location != FollowerLocation.Base ||
                    DrivesLocally(body.Brain.Info.ID) || !body.CompletedQuestIcon.transform.parent.gameObject.activeInHierarchy) continue;
                bool done = false;
                foreach (ObjectivesData objective in DataManager.Instance.Objectives)
                    done |= objective is Objectives_TalkToFollower talk && talk.Follower == body.Brain.Info.ID && string.IsNullOrEmpty(talk.ResponseTerm);
                if (done != body.CompletedQuestIcon.activeSelf) body.ShowCompletedQuestIcon(done);
            }
        }

        // ---------------- TALKS ----------------

        internal void OnTalkStarted(Follower body)
        {
            if (!Connected || body?.Brain?.Info == null) return;
            int id = body.Brain.Info.ID;
            if (!_talks.Add(id)) return;
            _busySince = Time.unscaledTime;
            if (Host) _leases.Acquire(id, LocalId, FollowerLease.Talk);
            else Order(new FollowerOrder { Kind = FollowerOrderKind.TalkBegin, FollowerId = id });
        }

        internal void OnTalkClosed(Follower body)
        {
            if (body?.Brain?.Info != null) EndTalk(body.Brain.Info.ID);
        }

        private void EndTalk(int id)
        {
            if (!_talks.Remove(id)) return;
            if (!Host)
            {
                Order(new FollowerOrder { Kind = FollowerOrderKind.TalkEnd, FollowerId = id });
                if (_views.ContainsKey(id) && !_dueViews.ContainsKey(id)) _dueViews[id] = Time.unscaledTime + 1f;
            }
            else if (_leases.Release(id, LocalId, FollowerLease.Talk))
            {
                FollowerBrain.FindBrainByID(id)?.CheckChangeTask();
            }
        }

        // Host: whoever a player deals with neither acts nor gets new work, while the rest of the cult lives on.
        internal bool StandsStill(FollowerBrain brain) => _leases.Any && brain?.Info != null && _leases.Contains(brain.Info.ID);

        // ---------------- CLIENT: THE HOST'S TASKS ----------------

        private bool IsMirror(FollowerTask task, out FollowerBrain brain)
        {
            brain = null;
            if (_mirrors.Count == 0) return false;
            brain = FollowerNative.TaskBrain(task);
            return brain?.Info != null && _mirrors.TryGetValue(brain.Info.ID, out FollowerTask mirror) && ReferenceEquals(mirror, task);
        }

        internal bool IsMirror(FollowerTask task) => IsMirror(task, out _);

        // Native code that starts, cleans up or simulates the current task must not touch a passive copy.
        internal void DropMirror(FollowerBrain brain)
        {
            if (_mirrors.Count == 0 || brain?.Info == null) return;
            int id = brain.Info.ID;
            if (!_mirrors.TryGetValue(id, out FollowerTask mirror)) return;
            ref FollowerTask current = ref FollowerNative.CurrentTask(brain);
            if (ReferenceEquals(current, mirror)) current = null;
            _mirrors.Remove(id);
            _shownViews.Remove(id);
            if (_views.ContainsKey(id) && !_dueViews.ContainsKey(id)) _dueViews[id] = 0f;
        }

        private void SetMirror(FollowerBrain brain, FollowerTask task)
        {
            _mirrors[brain.Info.ID] = task;
            FollowerNative.CurrentTask(brain) = task;
            brain.ShouldReconsiderTask = false;
        }

        internal void BeginReplay() => _replaying++;
        internal void EndReplay() => _replaying--;

        // Native bodies roll a few random thoughts when they appear. The host's body has done so already.
        internal void BeginBody()
        {
            _replaying++;
            _initialising++;
        }

        internal void EndBody()
        {
            _replaying--;
            _initialising--;
        }

        internal bool AllowsThoughts => _initialising == 0 || !Client;
        internal bool IsClient => Client;

        // Around every HardSwapToTask and TransitionToTask. False when the native change must not happen here.
        internal bool BeforeTaskChange(FollowerBrain brain, FollowerTask next)
        {
            if (!Client) return true;
            DropMirror(brain);
            FollowerInfo info = brain._directInfoAccess;
            if (info.IsFakeBrain || StoryRunning || IsWaiting(info) || _runtime.SplitLocationSync.OwnsFollower(info.ID)) return true;
            int id = info.ID;
            bool manual = next is FollowerTask_ManualControl;
            // A brain gives itself its first task while it is being constructed.
            if (Replaying || FollowerBrain.FindBrainByID(id) != brain) return next == null || manual;

            if (next == null)
            {
                Order(WithPosition(new FollowerOrder { Kind = FollowerOrderKind.Complete, FollowerId = id, EndsHold = _holds.Contains(id) }, brain));
                EndHold(id);
                return true;
            }
            if (manual)
            {
                if (_holds.Add(id)) Order(new FollowerOrder { Kind = FollowerOrderKind.Hold, FollowerId = id });
                return true;
            }

            var order = new FollowerOrder { Kind = FollowerOrderKind.Assign, FollowerId = id, EndsHold = _holds.Contains(id) };
            FollowerNative.Describe(next, ref order);
            Order(WithPosition(order, brain));
            EndHold(id);
            _replaying++;
            try { brain.HardSwapToTask(null); }
            finally { _replaying--; }
            next.ReleaseReservations();
            FollowerNative.TaskBrain(next) = brain;
            SetMirror(brain, next);
            _shownViews.Remove(id);

            Follower body = FindBody(id);
            if (body == null) return false;
            body.ClearPath();
            // Vanilla's next task would have cut a running timed animation short, together with its callback.
            if (body.State.CURRENT_STATE == StateMachine.State.TimedAction) body.State.CURRENT_STATE = StateMachine.State.Idle;
            if (body.Interaction_FollowerInteraction != null) body.Interaction_FollowerInteraction.enabled = !next.DisablePickUpInteraction;
            return false;
        }

        // End and Abort called on the task itself.
        internal bool BeforeTaskEnd(FollowerTask task)
        {
            if (!IsMirror(task, out FollowerBrain brain)) return true;
            DropMirror(brain);
            if (Replaying || StoryRunning) return false;
            Order(new FollowerOrder { Kind = FollowerOrderKind.Complete, FollowerId = brain.Info.ID });
            _dueViews[brain.Info.ID] = Time.unscaledTime + 1f;
            return false;
        }

        internal bool BeforeTaskArrive(FollowerTask task)
        {
            if (!IsMirror(task, out FollowerBrain brain)) return true;
            if (!Replaying && !StoryRunning) Order(new FollowerOrder { Kind = FollowerOrderKind.Arrive, FollowerId = brain.Info.ID });
            return false;
        }

        internal void OnOverrideTask(FollowerBrain brain, FollowerTaskType type, StructureBrain.TYPES structure)
        {
            if (!Client || Replaying || StoryRunning || brain._directInfoAccess.IsFakeBrain || IsWaiting(brain._directInfoAccess)) return;
            Order(new FollowerOrder
            {
                Kind = FollowerOrderKind.Override,
                FollowerId = brain.Info.ID,
                TaskType = (int)type,
                Number = (int)structure
            });
        }

        internal void OnLightningStopped(Follower body)
        {
            if (Client && body?.Brain?.Info != null)
                Order(new FollowerOrder { Kind = FollowerOrderKind.LightningStopped, FollowerId = body.Brain.Info.ID });
        }

        private void EndHold(int id)
        {
            if (!_holds.Remove(id)) return;
            // The host answers with a new view. The stored one is from before the talk.
            if (_views.ContainsKey(id)) _dueViews[id] = Time.unscaledTime + 1f;
        }

        // Watching a ceremony, this player deals with nobody. Whoever is still held from before belongs to the host again.
        private void LetGoForCeremony()
        {
            if (_holds.Count == 0 || PlayerFarming.Location != FollowerLocation.Church || !_runtime.CutsceneSync.IsMirroring) return;
            foreach (int id in new List<int>(_holds))
            {
                Order(new FollowerOrder { Kind = FollowerOrderKind.Complete, FollowerId = id, EndsHold = true });
                EndHold(id);
                if (_views.ContainsKey(id)) _dueViews[id] = 0f;
            }
        }

        // Some native code aborts its manual task directly, or its follower disappears.
        private void FindLostHolds()
        {
            if (_holds.Count == 0) return;
            _ids.Clear();
            foreach (int id in _holds)
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (brain == null || !(brain.CurrentTask is FollowerTask_ManualControl)) _ids.Add(id);
            }
            foreach (int id in _ids)
            {
                Order(new FollowerOrder { Kind = FollowerOrderKind.Complete, FollowerId = id, EndsHold = true });
                EndHold(id);
            }
        }

        private static FollowerOrder WithPosition(FollowerOrder order, FollowerBrain brain)
        {
            Follower body = order.EndsHold ? FindBody(brain.Info.ID) : null;
            if (body == null) return order;
            Vector3 position = body.transform.position;
            order.HasPosition = true;
            order.X = position.x;
            order.Y = position.y;
            order.Z = position.z;
            return order;
        }

        private void Order(FollowerOrder order)
        {
            if (Connected) _orders.Add(order);
        }

        // Together and after the data they rely on, so the host never sees half of a command.
        private void SendOrders()
        {
            if (_orders.Count == 0) return;
            _runtime.CultState.Flush();
            _send(FollowerPackets.List(FollowerMessage.Orders, _orders, (order, w) => order.Write(w)), DeliveryMode.ReliableOrdered);
            _orders.Clear();
        }

        private void SendPoses()
        {
            if (_holds.Count == 0) return;
            var poses = new List<FollowerPose>(_holds.Count);
            foreach (int id in _holds)
            {
                Follower body = FindBody(id);
                if (body == null || body.Spine == null || body.Spine.Skeleton == null) continue;
                TrackEntry track = body.Spine.AnimationState?.GetCurrent(1);
                Vector3 position = body.transform.position;
                poses.Add(new FollowerPose
                {
                    FollowerId = id,
                    X = position.x,
                    Y = position.y,
                    Z = position.z,
                    FacesRight = body.Spine.Skeleton.ScaleX < 0f,
                    Animation = track?.Animation?.Name,
                    Loop = track != null && track.Loop
                });
            }
            if (poses.Count > 0) _send(FollowerPackets.List(FollowerMessage.Poses, poses, (pose, w) => pose.Write(w)), DeliveryMode.UnreliableSequenced);
        }

        private void ShowDueViews(float now)
        {
            if (_dueViews.Count == 0 || StoryRunning) return;
            _ids.Clear();
            foreach (KeyValuePair<int, float> due in _dueViews)
                if (now >= due.Value && !DrivesLocally(due.Key)) _ids.Add(due.Key);
            foreach (int id in _ids)
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (brain == null || IsWaiting(brain._directInfoAccess) || _runtime.SplitLocationSync.OwnsFollower(id)) continue;
                _dueViews.Remove(id);
                if (_views.TryGetValue(id, out FollowerView view)) ShowView(brain, view, now);
            }
        }

        private const FollowerViewFlags Facing = FollowerViewFlags.FacesLeft | FollowerViewFlags.FacesRight;

        private static bool IsWalking(Follower body) => body.State != null && body.State.CURRENT_STATE == StateMachine.State.Moving;

        // Tasks turn followers to "the player", who is somebody else on each machine. The host's side counts.
        private void TurnBodies()
        {
            if (StoryRunning) return;
            foreach (KeyValuePair<int, FollowerView> shown in _shownViews)
            {
                FollowerViewFlags facing = shown.Value.Flags & Facing;
                if (facing == FollowerViewFlags.None || DrivesLocally(shown.Key)) continue;
                Follower body = FindBody(shown.Key);
                if (body == null || !body.isActiveAndEnabled || body.Spine?.Skeleton == null || IsWalking(body)) continue;
                Face(body, right: facing == FollowerViewFlags.FacesRight);
            }
        }

        // Turns the follower and not only the picture of them: the game draws everybody the way they face, and remembers it.
        private static void Face(Follower body, bool right)
        {
            SimpleSpineAnimator animator = body.SimpleAnimator;
            int side = right ? -1 : 1;
            if (animator != null && animator.AutomaticallySetFacing && body.State != null)
            {
                int Side(float angle) => (angle > 90f && angle < 270f ? 1 : -1) * (animator.ReverseFacing ? -1 : 1);
                if (Side(body.State.facingAngle) != side)
                {
                    // As much up or down as before, but to the other side.
                    float other = Mathf.Repeat(180f - body.State.facingAngle, 360f);
                    body.State.facingAngle = Side(other) == side ? other : Side(0f) == side ? 0f : 180f;
                }
                animator.Dir = side;
            }
            // Some of the game's own tasks turn only the picture.
            if (body.Spine.Skeleton.ScaleX * side < 0f) body.Spine.Skeleton.ScaleX = side;
        }

        // A ceremony is copied as it looks, and the game itself sometimes turns only the picture of somebody. It turns them again only when
        // the way it remembers changes, so whoever then walks off that way would do so backwards.
        private void TurnWalkers()
        {
            if (_runtime.CutsceneSync.IsPlaying) return;
            foreach (Follower body in Follower.Followers)
            {
                if (body == null || !body.isActiveAndEnabled || body.Spine?.Skeleton == null || !IsWalking(body)) continue;
                SimpleSpineAnimator animator = body.SimpleAnimator;
                if (animator != null && animator.AutomaticallySetFacing && animator.Dir != 0 && animator.Dir * body.Spine.Skeleton.ScaleX < 0f) body.Spine.Skeleton.ScaleX = animator.Dir;
            }
        }

        // Ceremonies and talks hide the bubbles, and it is the host's game that shows them again afterwards.
        private void ShowIcons(Follower body, in FollowerView view)
        {
            if (body == null || body.FollowerWarningIcons == null || (view.Flags & (FollowerViewFlags.IconsShown | FollowerViewFlags.IconsHidden)) == 0) return;
            bool shown = (view.Flags & FollowerViewFlags.IconsShown) != 0;
            if (body.FollowerWarningIcons.activeSelf == shown || DrivesLocally(view.FollowerId) || _runtime.CutsceneSync.IsPlaying) return;
            if (shown) body.ShowAllFollowerIcons(excludeLoyaltyBar: true);
            else body.HideAllFollowerIcons();
        }

        private void ShowView(FollowerBrain brain, FollowerView view, float now)
        {
            int id = view.FollowerId;
            bool current = _mirrors.TryGetValue(id, out FollowerTask mirror) && ReferenceEquals(FollowerNative.CurrentTask(brain), mirror) &&
                _shownViews.TryGetValue(id, out FollowerView shown) && shown.SameTask(view);
            if (!current)
            {
                DropMirror(brain);
                _dueViews.Remove(id);
                if (FollowerNative.CurrentTask(brain) != null)
                {
                    // Left over from story or loading, where this machine ran the task itself.
                    _replaying++;
                    try { brain.HardSwapToTask(null); }
                    finally { _replaying--; }
                    FollowerNative.CurrentTask(brain) = null;
                }
                mirror = FollowerNative.CreateMirror(view, brain);
                if (mirror != null) SetMirror(brain, mirror);
                brain.CheckChangeState();
            }
            _shownViews[id] = view;
            if (mirror is FollowerTask_GetAttention attention) attention.AutoInteract = (view.Flags & FollowerViewFlags.AutoInteract) != 0;

            Follower body = FindBody(id);
            if (body == null) return;
            ShowIcons(body, view);
            interaction_FollowerInteraction interaction = body.Interaction_FollowerInteraction;
            if (interaction != null)
            {
                interaction.enabled = (view.Flags & FollowerViewFlags.InteractionEnabled) != 0;
                interaction.Interactable = (view.Flags & FollowerViewFlags.Interactable) != 0;
                bool lightning = (view.Flags & FollowerViewFlags.LightningIncoming) != 0;
                if (lightning != interaction.LightningIncoming)
                {
                    FollowerNative.LightningIncoming(interaction) = lightning;
                    if (interaction.LightningContainer != null) interaction.LightningContainer.SetActive(lightning);
                }
            }
            bool returned = (view.Flags & FollowerViewFlags.MissionaryComplete) != 0;
            if (body.TryGetComponent(out Interaction_MissionaryComplete mission) && mission.enabled != returned)
            {
                mission.enabled = returned;
                mission.Interactable = returned;
            }
            if ((view.Flags & FollowerViewFlags.Fighting) != 0 && mirror is FollowerTask_FightFollower fight) ShowFight(body, fight, view, now);
        }

        private void ShowFight(Follower body, FollowerTask_FightFollower fight, in FollowerView view, float now)
        {
            if (!_mirrors.TryGetValue(view.OtherId, out FollowerTask other) || !(other is FollowerTask_FightFollower opponent))
            {
                // The opponent's view follows in a moment.
                _dueViews[view.FollowerId] = now + ViewInterval;
                return;
            }
            fight.OtherChatTask = opponent;
            opponent.OtherChatTask = fight;
            if (body.GetComponent<Interaction_BreakUpFight>() == null) body.gameObject.AddComponent<Interaction_BreakUpFight>().Init(body);
        }

        private void ShowBubble(int id, WorshipperBubble.SPEECH_TYPE type, float duration)
        {
            Follower body = FindBody(id);
            if (body == null || body.WorshipperBubble == null || DrivesLocally(id) || !Enum.IsDefined(typeof(WorshipperBubble.SPEECH_TYPE), type)) return;
            body.WorshipperBubble.gameObject.SetActive(true);
            body.WorshipperBubble.Play(type, duration);
        }

        // ---------------- HOST: THE CLIENT'S ORDERS ----------------

        private void CarryOut(FollowerOrder order)
        {
            int id = order.FollowerId;
            FollowerBrain brain = FollowerBrain.FindBrainByID(id);
            if (brain == null || brain._directInfoAccess.IsFakeBrain) return;
            // The host's player was first. Showing the task again puts the client's copy right.
            if (_leases.Blocks(id, ClientId))
            {
                _sentViews.Remove(id);
                return;
            }
            EndOvertakenHolds();
            bool held = _leases.Has(id, ClientId, FollowerLease.Hold);
            // The end of a hold that was refused or is already over.
            if (order.EndsHold && !held && order.Kind == FollowerOrderKind.Complete) return;

            switch (order.Kind)
            {
                case FollowerOrderKind.Hold:
                    _leases.Acquire(id, ClientId, FollowerLease.Hold);
                    if (held && _heldTasks.TryGetValue(id, out FollowerTask same) && ReferenceEquals(brain.CurrentTask, same)) break;
                    var hold = new FollowerTask_ManualControl();
                    _heldTasks[id] = hold;
                    brain.HardSwapToTask(hold);
                    break;
                case FollowerOrderKind.Complete:
                    Place(brain, order);
                    EndClientHold(id);
                    brain.CompleteCurrentTask();
                    break;
                case FollowerOrderKind.Assign:
                    Place(brain, order);
                    EndClientHold(id);
                    FollowerTask task = FollowerNative.Create(order, brain);
                    if (task != null) brain.HardSwapToTask(task);
                    else brain.CompleteCurrentTask();
                    break;
                case FollowerOrderKind.Arrive:
                    brain.CurrentTask?.Arrive();
                    break;
                case FollowerOrderKind.Override:
                    brain.SetPersonalOverrideTask((FollowerTaskType)order.TaskType, (StructureBrain.TYPES)order.Number);
                    break;
                case FollowerOrderKind.TalkBegin:
                    _leases.Acquire(id, ClientId, FollowerLease.Talk);
                    break;
                case FollowerOrderKind.TalkEnd:
                    if (_leases.Release(id, ClientId, FollowerLease.Talk)) brain.CheckChangeTask();
                    break;
                case FollowerOrderKind.LightningStopped:
                    interaction_FollowerInteraction interaction = FindBody(id)?.Interaction_FollowerInteraction;
                    if (interaction == null || !interaction.LightningIncoming) break;
                    FollowerNative.StruckByLightning(interaction) = true;
                    interaction.CancelLightningStrike();
                    break;
            }
        }

        private void EndClientHold(int id)
        {
            _leases.Release(id, ClientId, FollowerLease.Hold);
            _heldTasks.Remove(id);
            _poses.Remove(id);
        }

        private static void Place(FollowerBrain brain, in FollowerOrder order)
        {
            if (!order.HasPosition) return;
            var position = new Vector3(order.X, order.Y, order.Z);
            brain.LastPosition = position;
            Follower body = FindBody(brain.Info.ID);
            if (body != null) body.transform.position = position;
        }

        // The partner left, crashed or changed scene: nobody stays frozen and no newcomer stays taken.
        private void ReleaseClient()
        {
            foreach (int id in _leases.ReleaseAll(ClientId))
            {
                FollowerBrain brain = FollowerBrain.FindBrainByID(id);
                if (brain == null) continue;
                if (_heldTasks.TryGetValue(id, out FollowerTask task) && ReferenceEquals(brain.CurrentTask, task)) brain.CompleteCurrentTask();
                brain.CheckChangeTask();
            }
            _heldTasks.Clear();
            _poses.Clear();
            List<int> newcomers = _book.ReleaseAll(ClientId);
            if (newcomers.Count == 0) return;
            foreach (int id in newcomers) RestoreNewcomer(id);
            _newcomersDirty = true;
            PublishNewcomers();
        }

        // The host's game gave the follower something else to do, like going to a sermon. That counts, and nobody may drag them back.
        private void EndOvertakenHolds()
        {
            if (_heldTasks.Count == 0) return;
            _ids.Clear();
            foreach (KeyValuePair<int, FollowerTask> held in _heldTasks)
                if (FollowerBrain.FindBrainByID(held.Key) is FollowerBrain brain && brain.CurrentTask != null && !ReferenceEquals(brain.CurrentTask, held.Value)) _ids.Add(held.Key);
            foreach (int id in _ids)
            {
                _log.Info($"[FOLLOWER] {id} has something else to do; the partner's hold is over.");
                EndClientHold(id);
                _sentViews.Remove(id);
            }
        }

        private void MoveHeldBodies()
        {
            if (_poses.Count == 0) return;
            float t = 1f - Mathf.Exp(-12f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            foreach (FollowerPose pose in _poses.Values)
            {
                Follower body = FindBody(pose.FollowerId);
                if (body == null || !body.isActiveAndEnabled || body.Spine == null || body.Spine.Skeleton == null) continue;
                var target = new Vector3(pose.X, pose.Y, pose.Z);
                body.transform.position = Vector3.Distance(body.transform.position, target) > 5f ? target
                    : Vector3.Lerp(body.transform.position, target, t);
                Face(body, right: pose.FacesRight);
                TrackEntry track = body.Spine.AnimationState?.GetCurrent(1);
                if (!string.IsNullOrEmpty(pose.Animation) && track?.Animation?.Name != pose.Animation &&
                    body.Spine.Skeleton.Data.FindAnimation(pose.Animation) != null)
                    body.Spine.AnimationState.SetAnimation(1, pose.Animation, pose.Loop);
            }
        }

        private void SendViews()
        {
            _bodies.Clear();
            foreach (List<Follower> list in FollowerManager.Followers.Values)
            {
                if (list == null) continue;
                foreach (Follower body in list)
                    if (body != null && body.Brain?.Info != null) _bodies[body.Brain.Info.ID] = body;
            }

            _changedViews.Clear();
            foreach (FollowerBrain brain in FollowerBrain.AllBrains)
            {
                FollowerInfo info = brain._directInfoAccess;
                if (info == null || info.IsFakeBrain || IsWaiting(info)) continue;
                _bodies.TryGetValue(info.ID, out Follower body);
                FollowerView view = View(brain, body);
                bool known = _sentViews.TryGetValue(info.ID, out FollowerView sent);
                // Walking turns them by itself on both machines, so that is not worth a message.
                view.Flags |= body == null || body.Spine?.Skeleton == null ? FollowerViewFlags.None
                    : IsWalking(body) ? sent.Flags & Facing
                    : body.Spine.Skeleton.ScaleX < 0f ? FollowerViewFlags.FacesRight : FollowerViewFlags.FacesLeft;
                if (body != null && body.FollowerWarningIcons != null)
                    view.Flags |= body.FollowerWarningIcons.activeSelf ? FollowerViewFlags.IconsShown : FollowerViewFlags.IconsHidden;
                if (known && sent.Equals(view)) continue;
                _sentViews[info.ID] = view;
                _changedViews.Add(view);
            }
            if (_changedViews.Count == 0) return;
            _send(FollowerPackets.List(FollowerMessage.Views, _changedViews, (view, w) => view.Write(w)), DeliveryMode.ReliableOrdered);
        }

        private static FollowerView View(FollowerBrain brain, Follower body)
        {
            var view = new FollowerView { FollowerId = brain.Info.ID, Task = string.Empty, Text = string.Empty };
            FollowerTask task = brain.CurrentTask;
            if (task != null) FollowerNative.Describe(task, ref view);
            if (view.Text == null) view.Text = string.Empty;

            interaction_FollowerInteraction interaction = body != null && body.isActiveAndEnabled ? body.Interaction_FollowerInteraction : null;
            if (interaction != null)
            {
                if (interaction.enabled) view.Flags |= FollowerViewFlags.InteractionEnabled;
                if (interaction.Interactable) view.Flags |= FollowerViewFlags.Interactable;
                if (interaction.LightningIncoming) view.Flags |= FollowerViewFlags.LightningIncoming;
            }
            else
            {
                // Nobody stands there while the host's player is elsewhere, so apply what the task would have set.
                if (task == null || !task.DisablePickUpInteraction) view.Flags |= FollowerViewFlags.InteractionEnabled;
                bool caredFor = (task is FollowerTask_Child || task is FollowerTask_ChildZombie) && view.StructureId != 0;
                if (!caredFor && !(task is FollowerTask_Imprisoned) && !(task is FollowerTask_LeaveCult) && !(task is FollowerTask_ChosenChild) &&
                    !(task is FollowerTask_MissionaryComplete)) view.Flags |= FollowerViewFlags.Interactable;
            }
            if (task is FollowerTask_MissionaryComplete && brain._directInfoAccess.MissionaryRewards != null)
                view.Flags |= FollowerViewFlags.MissionaryComplete;
            return view;
        }

        internal void OnBubble(WorshipperBubble bubble, WorshipperBubble.SPEECH_TYPE type, float duration)
        {
            if (!Host || !Connected) return;
            Follower body = bubble.GetComponentInParent<Follower>();
            if (body == null || body.Brain?.Info == null || body.Brain._directInfoAccess.IsFakeBrain) return;
            NetWriter w = FollowerPackets.Begin(FollowerMessage.Bubble, 16);
            w.WriteInt32(body.Brain.Info.ID);
            w.WriteByte((byte)type);
            w.WriteSingle(duration);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }
    }
}
