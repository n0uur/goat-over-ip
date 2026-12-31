using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using Lamb.UI;
using Map;
using MMBiomeGeneration;
using Random = UnityEngine.Random;

namespace GoatOverIP.Plugin.Runtime
{
    // Door.NextLayer opens the adventure map rather than changing rooms. Let only the
    // host commit a path, then use the native node callbacks (including unlocks) on Goat.
    // Entering a place is the host's alone: it brings the host's whole map, so that both go
    // to the same place even if an event has redrawn the two maps differently.
    [HarmonyPatch]
    internal sealed class AdventureMapSync
    {
        private enum ActionKind : byte { Choose, Unlock, Shuffle, Cancel, Enter, Consider, Ask }
        private struct Choice
        {
            public int Seed, Step;
            public ActionKind Kind;
            public Point From, To;
            public string Blueprint;
        }

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly Queue<Choice> _pending = new Queue<Choice>();
        private UIAdventureMapOverlayController _overlay;
        private bool _applying;

        private sealed class Entry
        {
            public int Seed, Floor;
            public bool Initial;
            public Point To;
            public RunMap.Snapshot Map;
            public float At;
        }
        // The overlay of a slower or disturbed machine may still be opening.
        private const float OverlayWait = 4f;
        private Entry _entry;
        private bool _entering;
        private static AdventureMapSync Active => Plugin.Runtime?.AdventureMap;
        private bool Connected => _runtime.Session.HasRemotePlayers && _runtime.Session.Phase == ConnectionPhase.InGame;

        internal AdventureMapSync(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send)
        {
            _runtime = runtime;
            _send = send;
        }

        internal void Reset()
        {
            _pending.Clear();
            _overlay = null;
            _entry = null;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(UIAdventureMapOverlayController), "OnShowStarted")]
        private static void Open(UIAdventureMapOverlayController __instance)
        {
            var service = Active;
            if (service != null) service._overlay = __instance;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(UIAdventureMapOverlayController), "Update")]
        private static bool AllowShuffle() => Active?.Connected != true || !Active._runtime.Session.IsClient;

        [HarmonyPrefix, HarmonyPatch(typeof(UIAdventureMapOverlayController), nameof(UIAdventureMapOverlayController.OnCancelButtonInput))]
        private static bool AllowCancel() => Active?.Connected != true || Active._applying || Active._runtime.Session.IsHost;

        [HarmonyPostfix, HarmonyPatch(typeof(UIAdventureMapOverlayController), nameof(UIAdventureMapOverlayController.OnCancelButtonInput))]
        private static void Cancel(UIAdventureMapOverlayController __instance, bool ____didCancel)
        {
            var service = Active;
            if (!____didCancel || service?.Connected != true || !service._runtime.Session.IsHost ||
                MapManager.Instance == null || MapManager.Instance.CurrentNode == null) return;
            var current = __instance.NodeFromPoint(MapManager.Instance.CurrentNode.point);
            if (current != null) service.Publish(current, ActionKind.Cancel);
        }

        [HarmonyPostfix, HarmonyPatch(typeof(AdventureMapNode), nameof(AdventureMapNode.Configure))]
        private static void Configured(AdventureMapNode __instance)
        {
            var service = Active;
            if (service?.Connected != true || !service._runtime.Session.IsHost || service._overlay == null ||
                service._overlay.IsShowing || service._overlay.IsHiding || !service._overlay.isActiveAndEnabled ||
                MapManager.Instance == null || MapManager.Instance.CanShuffle) return;
            service.Publish(__instance, ActionKind.Shuffle);
        }

        [HarmonyPrefix, HarmonyPatch(typeof(UIAdventureMapOverlayController), nameof(UIAdventureMapOverlayController.OnNodeChosen))]
        private static bool Choose(AdventureMapNode node)
        {
            var service = Active;
            if (service?.Connected != true || service._applying) return true;
            if (service._runtime.Session.IsClient)
            {
                service.Publish(node, ActionKind.Ask);
                node.Punch();
                service._runtime.ShowToast("You asked to go here. The host decides.");
                return false;
            }
            var blueprint = node.NodeBlueprint;
            bool unlock = blueprint.HasCost && Inventory.GetItemQuantity(blueprint.CostType) >= blueprint.CostAmount;
            service.Publish(node, unlock ? ActionKind.Unlock : ActionKind.Choose);
            return true;
        }

        // The guest sees which place the host is thinking about.
        [HarmonyPostfix, HarmonyPatch(typeof(UIAdventureMapOverlayController), "OnNodeSelected")]
        private static void Consider(AdventureMapNode node)
        {
            var service = Active;
            if (service?.Connected == true && service._runtime.Session.IsHost && node?.MapNode != null) service.Publish(node, ActionKind.Consider);
        }

        /// <summary>The place highlighted on this screen.</summary>
        internal static AdventureMapNode Highlighted => MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.CurrentSelectable is MMButton button && button != null
            ? button.GetComponentInParent<AdventureMapNode>() : null;

        private void Publish(AdventureMapNode node, ActionKind kind)
        {
            var manager = MapManager.Instance;
            if (manager == null || manager.CurrentNode == null || BiomeGenerator.Instance == null) return;
            var w = new NetWriter(PacketType.AdventureMapChoice, 96);
            w.WriteByte((byte)kind);
            w.WriteInt32(BiomeGenerator.Instance.Seed);
            w.WriteInt32(manager.CurrentMap.path.Count);
            w.WriteInt32(manager.CurrentNode.point.x);
            w.WriteInt32(manager.CurrentNode.point.y);
            w.WriteInt32(node.MapNode.point.x);
            w.WriteInt32(node.MapNode.point.y);
            w.WriteString(node.MapNode.blueprint.name);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        internal void Handle(NetReader reader)
        {
            var kind = (ActionKind)reader.ReadByte();
            if (kind == ActionKind.Enter)
            {
                if (!_runtime.Session.IsClient) return;
                _pending.Clear();
                _entry = new Entry
                {
                    Seed = reader.ReadInt32(), Floor = reader.ReadInt32(), Initial = reader.ReadBool(),
                    To = new Point(reader.ReadInt32(), reader.ReadInt32()), Map = RunMap.Read(reader), At = UnityEngine.Time.unscaledTime
                };
                return;
            }
            // The host only takes wishes.
            if (_runtime.Session.IsHost != (kind == ActionKind.Ask)) return;
            _pending.Enqueue(new Choice
            {
                Kind = kind, Seed = reader.ReadInt32(), Step = reader.ReadInt32(),
                From = new Point(reader.ReadInt32(), reader.ReadInt32()), To = new Point(reader.ReadInt32(), reader.ReadInt32()),
                Blueprint = reader.ReadString()
            });
        }

        private void Enter()
        {
            MapManager manager = MapManager.Instance;
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (manager == null || biome == null || biome.CurrentRoom == null || MMTools.MMTransition.IsPlaying) return;
            if (_overlay == null)
            {
                if (UnityEngine.Time.unscaledTime - _entry.At > OverlayWait) manager.ShowMap(disableInput: true);
                return;
            }
            if (_overlay.IsShowing) return;
            Entry entry = _entry;
            _entry = null;
            RunMap.Install(entry.Map, biome, floor: false);
            Node place = manager.CurrentMap.GetNode(entry.To);
            // MapManager looks the place up on the screen, which may show another map.
            AdventureMapNode shown = _overlay.NodeFromPoint(entry.To);
            if (shown == null) shown = _overlay.GetComponentInChildren<AdventureMapNode>(includeInactive: true);
            _applying = _entering = true;
            try
            {
                shown.Configure(place);
                biome.Seed = entry.Seed;
                GameManager.CurrentDungeonFloor = entry.Floor;
                GameManager.InitialDungeonEnter = entry.Initial;
                manager.EnterNode(place);
            }
            finally { _applying = _entering = false; }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(MapManager), nameof(MapManager.EnterNode)), HarmonyPriority(Priority.First)]
        private static bool EnterTogether(Node mapNode)
        {
            AdventureMapSync service = Active;
            if (service?.Connected != true || BiomeGenerator.Instance == null) return true;
            if (service._runtime.Session.IsClient) return service._entering;
            var w = new NetWriter(PacketType.AdventureMapChoice, 4096);
            w.WriteByte((byte)ActionKind.Enter);
            w.WriteInt32(BiomeGenerator.Instance.Seed);
            w.WriteInt32(GameManager.CurrentDungeonFloor);
            w.WriteBool(GameManager.InitialDungeonEnter);
            w.WriteInt32(mapNode.point.x);
            w.WriteInt32(mapNode.point.y);
            RunMap.Write(w);
            service._send(w.ToArray(), DeliveryMode.ReliableOrdered);
            return true;
        }

        // The game shuffles paths and rewards with random numbers of its own.
        private static readonly System.Reflection.FieldInfo Shuffler = AccessTools.Field(typeof(ShufflingExtension), "rng");

        [HarmonyPrefix, HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GetMap))]
        private static void SeedMap()
        {
            if (Active?.Connected == true && BiomeGenerator.Instance != null)
                Shuffler.SetValue(null, new System.Random(BiomeGenerator.Instance.Seed));
        }

        internal void Tick()
        {
            if (_entry != null)
            {
                Enter();
                return;
            }
            if (_pending.Count == 0 || _overlay == null || _overlay.IsShowing || _overlay.IsHiding ||
                !_overlay.isActiveAndEnabled || BiomeGenerator.Instance == null) return;
            var manager = MapManager.Instance;
            if (manager == null || manager.CurrentNode == null) return;
            var choice = _pending.Dequeue();
            if (choice.Seed != BiomeGenerator.Instance.Seed || choice.Step != manager.CurrentMap.path.Count ||
                !choice.From.Equals(manager.CurrentNode.point)) return;
            if (choice.Kind == ActionKind.Cancel)
            {
                _applying = true;
                try { _overlay.OnCancelButtonInput(); }
                finally { _applying = false; }
                return;
            }
            var node = _overlay.NodeFromPoint(choice.To);
            if (node == null) return;
            if (choice.Kind == ActionKind.Consider)
            {
                MonoSingleton<src.UINavigator.UINavigatorNew>.Instance.NavigateToNew(node.Button);
                return;
            }
            if (choice.Kind == ActionKind.Ask)
            {
                node.Punch();
                _runtime.ShowToast($"{_runtime.Session.GetPrimaryRemote()?.Name ?? "Your partner"} would like to go here.");
                return;
            }
            if (node.MapNode.blueprint.name != choice.Blueprint)
            {
                var blueprint = manager.DungeonConfig.nodeBlueprints.Find(b => b.name == choice.Blueprint);
                if (blueprint == null) return;
                node.MapNode.blueprint = blueprint;
                node.MapNode.nodeType = blueprint.nodeType;
                node.MapNode.Hidden = false;
                node.Configure(node.MapNode);
            }
            if (choice.Kind == ActionKind.Shuffle)
            {
                manager.CanShuffle = false;
                node.Punch();
                return;
            }
            if (!manager.CurrentNode.outgoing.Contains(choice.To)) return;
            if (choice.Kind == ActionKind.Unlock)
            {
                // The inventory debit comes separately from the host, never spend twice.
                if (node.NodeBlueprint.HasCost) node.UnlockNode();
                return;
            }
            _applying = true;
            try { _overlay.OnNodeChosen(node); }
            finally { _applying = false; }
        }

        // EnterNode chooses room prefab variants using the ambient Unity RNG. Isolate that
        // draw from camera effects, input timing and other per-machine random consumers.
        [HarmonyPrefix, HarmonyPatch(typeof(MapManager), nameof(MapManager.EnterNode))]
        private static void SeedChoice(Node mapNode, out Random.State? __state)
        {
            __state = null;
            if (Active?.Connected != true || BiomeGenerator.Instance == null) return;
            __state = Random.state;
            Random.InitState(BiomeGenerator.Instance.Seed ^ (mapNode.point.x * 397) ^ mapNode.point.y);
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(MapManager), nameof(MapManager.EnterNode))]
        private static void RestoreRandom(Random.State? __state)
        {
            if (__state.HasValue) Random.state = __state.Value;
        }
    }
}
