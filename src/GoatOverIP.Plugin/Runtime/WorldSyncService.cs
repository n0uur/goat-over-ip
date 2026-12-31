using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using Data.Serialization;
using MessagePack;
using MMTools;
using Spine;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class WorldSyncService
    {
        private readonly FileLogger _log;
        private readonly SessionState _session;
        private readonly InteractionSyncService _interactions;
        private readonly Action<byte[], DeliveryMode> _sendToHostOrBroadcast;
        private readonly Action<int, byte[], DeliveryMode> _sendToPeer;

        private static readonly HarmonyLib.AccessTools.FieldRef<Inventory.ItemAddedToDungeonInventory> BagChanged =
            HarmonyLib.AccessTools.StaticFieldRefAccess<Inventory.ItemAddedToDungeonInventory>(
                HarmonyLib.AccessTools.Field(typeof(Inventory), "OnItemAddedToDungeonInventory"));

        // Re-entrancy guards so applying an authoritative network update doesn't re-broadcast it.
        public bool IsApplyingInventoryFromNet { get; private set; }

        // Followers animate the body on track 1. Track 0 is the face.
        internal const int BodyTrack = 1;

        // Smooth follower target positions on Client.
        private readonly Dictionary<int, Vector3> _remoteFollowerTargets = new Dictionary<int, Vector3>();
        private sealed class Errand
        {
            public int Structure;
            public Type Job;
            public Vector3 Place, Work;
            public float SetOff;
        }

        // Rocks and buildings are in the way of whoever walks to them.
        private const float NearEnough = 4f, WalkBegins = 1.5f, WalkAgain = 5f;

        private readonly Dictionary<int, Errand> _errands = new Dictionary<int, Errand>();
        private readonly Dictionary<int, Follower> _bodies = new Dictionary<int, Follower>();

        public WorldSyncService(
            FileLogger log,
            SessionState session,
            InteractionSyncService interactions,
            Action<byte[], DeliveryMode> sendToHostOrBroadcast,
            Action<int, byte[], DeliveryMode> sendToPeer)
        {
            _log = log;
            _session = session;
            _interactions = interactions;
            _sendToHostOrBroadcast = sendToHostOrBroadcast;
            _sendToPeer = sendToPeer;
        }

        public void Reset()
        {
            _remoteFollowerTargets.Clear();
            _errands.Clear();
        }

        // ---------------- TIME & WEATHER ----------------

        public void HostBroadcastTime()
        {
            if (!_session.IsHost || !_session.HasRemotePlayers || DataManager.Instance == null)
            {
                return;
            }

            int season = (int)SeasonsManager.CurrentSeason;
            var controller = WeatherSystemController.Instance;
            int weather = controller != null ? (int)controller.CurrentWeatherType : -1;
            int strength = controller != null ? (int)controller.CurrentWeatherStrength : 0;

            byte[] pkt = PacketBuilder.BuildTimeSync(
                TimeManager.CurrentDay,
                TimeManager.CurrentGameTime,
                (int)TimeManager.CurrentPhase,
                season,
                SeasonsManager.SeasonTimestamp, weather, strength, (int)PlayerFarming.Location);

            _sendToHostOrBroadcast(pkt, DeliveryMode.UnreliableSequenced);
        }

        public void ClientApplyTime(NetReader r)
        {
            int day = r.ReadInt32();
            float gameTime = r.ReadSingle();
            int phase = r.ReadInt32();
            int season = r.ReadInt32();
            int seasonTimestamp = r.ReadInt32();
            int weather = r.ReadInt32();
            int strength = r.ReadInt32();
            int location = r.ReadInt32();

            if (DataManager.Instance == null) return;

            ClientClock.SetDay(day, phase);
            if (Mathf.Abs(DataManager.Instance.CurrentGameTime - gameTime) > 1.5f)
            {
                DataManager.Instance.CurrentGameTime = gameTime;
            }
            else
            {
                DataManager.Instance.CurrentGameTime = Mathf.Lerp(DataManager.Instance.CurrentGameTime, gameTime, 0.35f);
            }

            ClientClock.SetSeason((SeasonsManager.Season)season);
            SeasonsManager.SeasonTimestamp = seasonTimestamp;
            var controller = WeatherSystemController.Instance;
            if (weather >= 0 && controller != null && !MMTransition.IsPlaying && location == (int)PlayerFarming.Location &&
                ((int)controller.CurrentWeatherType != weather || (int)controller.CurrentWeatherStrength != strength))
                controller.SetWeather((WeatherSystemController.WeatherType)weather,
                    (WeatherSystemController.WeatherStrength)strength, 1f, allowNone: true);
        }

        // ---------------- INVENTORY ----------------

        public void HostBroadcastInventorySnapshot(int targetPeerId = -1)
        {
            if (!_session.IsHost || !_session.HasRemotePlayers || DataManager.Instance == null) return;
            var w = BeginInventory(true, Inventory.items.Count + Inventory.itemsDungeon.Count);
            foreach (var item in Inventory.items) WriteItem(w, item, item.type, false);
            foreach (var item in Inventory.itemsDungeon) WriteItem(w, item, item.type, true);
            if (targetPeerId >= 0) _sendToPeer(targetPeerId, w.ToArray(), DeliveryMode.ReliableOrdered);
            else _sendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private static NetWriter BeginInventory(bool full, int count) => InventorySnapshot.Begin(full, count,
            Inventory.Souls, DataManager.Instance.CompletedDoctrineStones, UpgradeSystem.DisciplePoints);

        private static void WriteItem(NetWriter w, InventoryItem item, int type, bool dungeon, int change = 0) =>
            new InventoryRow(type, item?.quantity ?? 0, item?.QuantityReserved ?? 0, dungeon, change).Write(w);

        private void SendQuantity(int type, int change = 0)
        {
            var w = BeginInventory(false, 2);
            WriteItem(w, Inventory.GetItemByType(type), type, false, change);
            WriteItem(w, Inventory.GetDungeonItemByType(type), type, true);
            _sendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        public void OnLocalInventoryChanged(int itemType, int delta, bool forceNormal, int reserved = 0)
        {
            if (IsApplyingInventoryFromNet || !_session.HasRemotePlayers || _session.Phase != ConnectionPhase.InGame ||
                (Plugin.Runtime.CutsceneSync.SuppressClientWorldEffects && Plugin.Runtime.LootSync.Paying == 0))
            {
                return;
            }

            if (_session.IsHost)
            {
                SendQuantity(itemType, delta);
            }
            else if (_session.IsClient)
            {
                // Whether something belongs in the bag of a crusade depends on where it was picked up, which only this machine knows.
                forceNormal |= MMBiomeGeneration.BiomeGenerator.Instance == null;
                byte[] req = PacketBuilder.BuildInventoryDeltaRequest(_session.LocalPlayerId, itemType, delta, forceNormal, reserved);
                _sendToHostOrBroadcast(req, DeliveryMode.ReliableOrdered);
            }
        }

        public void HostHandleInventoryDeltaRequest(int peerId, NetReader r)
        {
            byte playerId = r.ReadByte();
            int itemType = r.ReadInt32();
            int delta = r.ReadInt32();
            bool forceNormal = r.ReadBool();
            int reserved = r.ReadInt32();
            if (!_session.IsHost || DataManager.Instance == null || !_session.TryGetRemoteByPeer(peerId, out var peer)
                || peer.PlayerId != playerId) return;

            int current = Inventory.GetItemQuantity(itemType);
            if (!InventorySnapshot.CanApply(current, Inventory.GetItemByType(itemType)?.QuantityReserved ?? 0, delta, reserved))
            {
                // Atomic spend validation: reject overspend and re-sync exact authoritative quantity to Client.
                _sendToPeer(peerId, PacketBuilder.BuildToast("Your partner just spent that."), DeliveryMode.ReliableOrdered);
                SendQuantity(itemType);
                return;
            }

            IsApplyingInventoryFromNet = true;
            try
            {
                if (delta > 0)
                {
                    Inventory.AddItem(itemType, delta, true);
                    if (!forceNormal) AddToBag(itemType, delta);
                }
                else if (delta < 0 || reserved != 0)
                {
                    Inventory.ChangeItemQuantity(itemType, delta, reserved);
                }
            }
            finally
            {
                IsApplyingInventoryFromNet = false;
            }

            SendQuantity(itemType);
        }

        // Inventory.AddItemDungeon, which would also explain the bag to a player who is not on a crusade.
        private static void AddToBag(int type, int quantity)
        {
            InventoryItem item = Inventory.GetDungeonItemByType(type);
            if (item == null)
            {
                item = new InventoryItem();
                item.Init(type, 0);
                Inventory.itemsDungeon.Add(item);
            }
            item.quantity += quantity;
            BagChanged()?.Invoke((InventoryItem.ITEM_TYPE)type);
        }

        // The popup native shows for this player's own items. In a shared scene this machine's copy of it shows its own.
        private static void Announce(int type, int change)
        {
            NotificationCentre centre = NotificationCentre.Instance;
            // Inventory.ChangeItemQuantity keeps these three elsewhere and says nothing when they are spent.
            if (change < 0 && (InventoryItem.ITEM_TYPE)type is InventoryItem.ITEM_TYPE.SOUL or InventoryItem.ITEM_TYPE.DOCTRINE_STONE or (InventoryItem.ITEM_TYPE)85) return;
            if (change == 0 || centre == null || !centre.isActiveAndEnabled || Plugin.Runtime.CutsceneSync.SuppressClientWorldEffects ||
                !centre.CheckToShowHUD((InventoryItem.ITEM_TYPE)type)) return;
            centre.PlayItemNotification((InventoryItem.ITEM_TYPE)type, change);
        }

        public void ClientApplyInventorySync(NetReader r)
        {
            if (!_session.IsClient || DataManager.Instance == null) return;

            IsApplyingInventoryFromNet = true;
            try
            {
                InventorySnapshot.Apply(r, BeginApplyInventory, ApplyInventoryRow);
                Inventory.OnInventoryUpdated?.Invoke();
                // The bag shown during a crusade redraws only for this, whatever the item.
                BagChanged()?.Invoke(InventoryItem.ITEM_TYPE.NONE);
            }
            finally
            {
                IsApplyingInventoryFromNet = false;
            }
        }

        private static void BeginApplyInventory(bool full, int souls, int stones, int points)
        {
            Inventory.Souls = souls;
            DataManager.Instance.CompletedDoctrineStones = stones;
            if (UpgradeSystem.DisciplePoints != points) UpgradeSystem.DisciplePoints = points;
            if (!full) return;
            Inventory.items.Clear();
            if (!Plugin.Runtime.StorySync.CountsBag) Inventory.itemsDungeon.Clear();
        }

        private static void ApplyInventoryRow(InventoryRow row)
        {
            if (row.Dungeon && Plugin.Runtime.StorySync.CountsBag) return;
            var list = row.Dungeon ? Inventory.itemsDungeon : Inventory.items;
            var item = row.Dungeon ? Inventory.GetDungeonItemByType(row.Type) : Inventory.GetItemByType(row.Type);
            if (row.Quantity <= 0)
            {
                if (item != null) list.Remove(item);
                Announce(row.Type, row.Change);
                return;
            }
            if (item == null)
            {
                item = new InventoryItem();
                item.Init(row.Type, row.Quantity);
                list.Add(item);
            }
            else item.quantity = row.Quantity;
            item.QuantityReserved = row.Reserved;
            Announce(row.Type, row.Change);
        }

        // ---------------- FOLLOWERS ----------------

        // This machine moves the follower itself: a talk, a welcome or a ceremony.
        private bool IsLocal(int follower) => _interactions.LocalFocus.IsFollower(follower) ||
            Plugin.Runtime.FollowerSync.DrivesLocally(follower) || Plugin.Runtime.SplitLocationSync.OwnsFollower(follower);

        // Bed rest looks up the follower's bed without checking that it still exists.
        private static int Workplace(FollowerBrain brain) =>
            brain.CurrentTask is FollowerTask_SleepBedRest && brain.GetAssignedDwellingStructure() == null ? 0 : WorkPose.TargetOf(brain.CurrentTask);

        public void HostBroadcastFollowers()
        {
            RemotePlayerInfo partner = _session.GetPrimaryRemote();
            if (!_session.IsHost || partner == null) return;

            var entries = new List<FollowerSyncEntry>();
            foreach (Follower f in Follower.Followers)
            {
                if (f == null || f.Brain?.Info == null) continue;
                TrackEntry track = f.Spine != null ? f.Spine.AnimationState?.GetCurrent(BodyTrack) : null;
                Vector3 pos = f.transform.position;
                entries.Add(new FollowerSyncEntry
                {
                    FollowerId = f.Brain.Info.ID,
                    PosX = pos.x,
                    PosY = pos.y,
                    PosZ = pos.z,
                    FacingAngle = f.State != null ? f.State.facingAngle : 0f,
                    AnimName = track?.Animation?.Name,
                    AnimLoop = track == null || track.Loop
                });
            }
            foreach (SimFollower f in FollowerManager.SimFollowersAtLocation((FollowerLocation)partner.Location))
            {
                if (f.Retired || f.Brain?.Info == null) continue;
                entries.Add(new FollowerSyncEntry
                {
                    FollowerId = f.Brain.Info.ID,
                    Simulated = true,
                    StructureId = Workplace(f.Brain)
                });
            }
            if (entries.Count == 0) return;

            var w = new NetWriter(PacketType.FollowerBatchSync, 16 + entries.Count * 48);
            w.WriteInt32(entries.Count);
            foreach (FollowerSyncEntry entry in entries) entry.WriteTo(w);
            _sendToHostOrBroadcast(w.ToArray(), DeliveryMode.UnreliableSequenced);
        }

        public void ClientApplyFollowerBatch(NetReader r)
        {
            int count = r.ReadInt32();
            _bodies.Clear();
            foreach (Follower f in Follower.Followers)
                if (f != null && f.Brain?.Info != null) _bodies[f.Brain.Info.ID] = f;

            for (int i = 0; i < count; i++)
            {
                FollowerSyncEntry entry = FollowerSyncEntry.ReadFrom(r);
                if (!_bodies.TryGetValue(entry.FollowerId, out Follower f) ||
                    IsLocal(entry.FollowerId)) continue;
                if (entry.Simulated)
                {
                    SendOnErrand(f, entry);
                    continue;
                }

                if (_errands.Remove(entry.FollowerId)) WorkPose.Settle(f);
                var target = new Vector3(entry.PosX, entry.PosY, entry.PosZ);
                _remoteFollowerTargets[entry.FollowerId] = target;
                if (Vector3.Distance(f.transform.position, target) > 5f) f.transform.position = target;
                if (f.State != null) f.State.facingAngle = entry.FacingAngle;

                if (string.IsNullOrEmpty(entry.AnimName) || f.Spine?.AnimationState == null) continue;
                TrackEntry current = f.Spine.AnimationState.GetCurrent(BodyTrack);
                if (current?.Animation?.Name != entry.AnimName && f.Spine.Skeleton.Data.FindAnimation(entry.AnimName) != null)
                    f.Spine.AnimationState.SetAnimation(BodyTrack, entry.AnimName, entry.AnimLoop);
            }
        }

        // Walks the local body to where the host's follower works. Stats and results arrive as cult data.
        private void SendOnErrand(Follower f, FollowerSyncEntry entry)
        {
            _remoteFollowerTargets.Remove(entry.FollowerId);
            FollowerTask task = f.Brain.CurrentTask;
            string pose = WorkPose.Of(task, entry.StructureId);
            if (_errands.TryGetValue(entry.FollowerId, out Errand errand) && errand.Structure == entry.StructureId && errand.Job == task?.GetType())
            {
                if (f.State == null || f.State.CURRENT_STATE == StateMachine.State.Moving) return;
                if (errand.Structure == 0)
                {
                    if (WorkPose.IsAnywhere(task)) WorkPose.Begin(f, pose, f.transform.position);
                    return;
                }
                float left = Vector2.Distance(f.transform.position, errand.Place), since = Time.time - errand.SetOff;
                if (left < 1f || left < NearEnough && since > WalkBegins)
                {
                    if (pose == null) return;
                    WorkPose.Begin(f, pose, errand.Work);
                    // The path ends beside it when something is in the way.
                    _remoteFollowerTargets[entry.FollowerId] = errand.Place;
                }
                else if (since > WalkAgain)
                {
                    errand.SetOff = Time.time;
                    f.GoTo(errand.Place, null);
                }
                return;
            }
            errand = new Errand { Job = task?.GetType(), SetOff = Time.time };
            _errands[entry.FollowerId] = errand;
            // Whatever the host's body did last must not go on for ever.
            WorkPose.Settle(f);
            // Not here yet, or nowhere in particular: the first is asked again with the next batch.
            if (entry.StructureId == 0 || !StructureBrain.TryFindBrainByID(in entry.StructureId, out StructureBrain brain)) return;
            errand.Structure = entry.StructureId;
            errand.Work = brain.Data.Position;
            errand.Place = WorkPose.Spot(f, task, brain);
            f.GoTo(errand.Place, null);
        }

        public void ClientTickFollowerInterpolation(float deltaTime)
        {
            if (!_session.IsClient || _remoteFollowerTargets.Count == 0 || Follower.Followers == null)
            {
                return;
            }

            float t = 1f - Mathf.Exp(-10f * Mathf.Clamp(deltaTime, 0.001f, 0.1f));
            for (int i = 0; i < Follower.Followers.Count; i++)
            {
                Follower f = Follower.Followers[i];
                if (f == null || f.Brain?.Info == null) continue;
                int id = f.Brain.Info.ID;
                if (IsLocal(id))
                {
                    continue;
                }
                if (_remoteFollowerTargets.TryGetValue(id, out Vector3 target))
                {
                    f.transform.position = Vector3.Lerp(f.transform.position, target, t);
                }
            }
        }
    }
}
