using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // Scenes in crusade rooms that vanilla runs once for a screen both players look at.
    [HarmonyPatch]
    internal static class CrusadeScenePatches
    {
        private static CutsceneSyncService Sync => Plugin.Runtime?.CutsceneSync;
        private static bool Together => Sync?.PartnerHere == true;
        private static bool IsClient => Plugin.Runtime?.Session?.IsClient == true;
        private static PlayerFarming Lamb => PlayerFarming.players.FirstOrDefault(p => p != null && p.isLamb);

        // ---------------- BISHOPS ----------------

        // Other bishops who come along are part of the first one's scene.
        private static int _companions;
        // The client is inside a bishop's coroutine.
        private static int _leaderSteps;

        [HarmonyPrefix, HarmonyPatch(typeof(DungeonLeaderMechanics), nameof(DungeonLeaderMechanics.SpawnOtherLeader))]
        private static void Companion() => _companions++;

        [HarmonyFinalizer, HarmonyPatch(typeof(DungeonLeaderMechanics), nameof(DungeonLeaderMechanics.SpawnOtherLeader))]
        private static void CompanionEnd() => _companions--;

        [HarmonyPatch]
        private static class LeaderIntroPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() =>
                CutsceneSyncService.LeaderIntros.Select(name => (MethodBase)AccessTools.DeclaredMethod(typeof(DungeonLeaderMechanics), name));

            private static bool Prefix(DungeonLeaderMechanics __instance, MethodBase __originalMethod, ref IEnumerator __result)
            {
                if (Sync == null || Sync.BeforeLeaderIntro(__instance, __originalMethod.Name, _companions > 0)) return true;
                __result = Nothing();
                return false;
            }

            private static void Postfix(ref IEnumerator __result)
            {
                if (IsClient) __result = Steps(__result);
            }
        }

        private static IEnumerator Nothing()
        {
            yield break;
        }

        private static IEnumerator Steps(IEnumerator native)
        {
            while (true)
            {
                _leaderSteps++;
                bool more;
                try { more = native.MoveNext(); }
                finally { _leaderSteps--; }
                if (!more) yield break;
                yield return native.Current;
            }
        }

        // The ground shakes and random things break. The host's game says which.
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static bool BreakWithHost(Health __instance, ref bool __result)
        {
            if (_leaderSteps == 0 || !Together || __instance.team != Health.Team.Neutral) return true;
            __result = false;
            return false;
        }

        // They talk to the main player, which is another one in each game.
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(Interaction_SimpleConversation), nameof(Interaction_SimpleConversation.OnInteract), typeof(StateMachine))]
        private static void TalkToLamb(ref StateMachine state)
        {
            if (_leaderSteps > 0 && Together && Lamb != null) state = Lamb.state;
        }

        // ---------------- LINGERING PRESENCE ----------------

        // One player is lifted up and one curse is given, not one in each game.
        [HarmonyPostfix, HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(Interaction_PlayerDebuff), "DebuffIE")]
        private static void DebuffLamb(Interaction_PlayerDebuff __instance, ref IEnumerator __result) => __result = ForLamb(__instance, __result);

        private static IEnumerator ForLamb(Interaction_PlayerDebuff room, IEnumerator native)
        {
            while (true)
            {
                if (Together && Lamb != null) room.playerFarming = Lamb;
                if (!native.MoveNext()) yield break;
                yield return native.Current;
            }
        }

        private static bool _cursing;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_PlayerDebuff), "GiveDebuff")]
        private static void SameCurse(Interaction_PlayerDebuff __instance, out (UnityEngine.Random.State Random, IDisposable Quiet)? __state)
        {
            __state = null;
            // It calls itself again when a curse would do nothing.
            if (_cursing || !RoomLayout.Active || !Together) return;
            _cursing = true;
            __state = (UnityEngine.Random.state, Plugin.Runtime.CultState?.Quiet());
            UnityEngine.Random.InitState(RoomLayout.SeedOf(__instance));
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(Interaction_PlayerDebuff), "GiveDebuff")]
        private static void SameCurseEnd((UnityEngine.Random.State Random, IDisposable Quiet)? __state)
        {
            if (!__state.HasValue) return;
            _cursing = false;
            UnityEngine.Random.state = __state.Value.Random;
            __state.Value.Quiet?.Dispose();
        }

        // The bag is the host's.
        [HarmonyPrefix, HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveDungeonItemsFromInventory))]
        private static bool LoseBag() => !_cursing || !IsClient;

        // ---------------- PLACES ON THE WORLD MAP ----------------

        private static readonly HashSet<FollowerLocation> Known = new HashSet<FollowerLocation>();

        /// <summary>Called every frame: what this player knew before the current scene.</summary>
        internal static void RememberPlaces()
        {
            if (!IsClient || DataManager.Instance == null || Sync.IsPlaying || MMTools.MMConversation.isPlaying ||
                Known.Count == DataManager.Instance.DiscoveredLocations.Count) return;
            Known.Clear();
            Known.UnionWith(DataManager.Instance.DiscoveredLocations);
        }

        // The host's discovery usually arrives before this game gets to show it, and a known place is not revealed again.
        [HarmonyPrefix, HarmonyPatch(typeof(UnlockMapLocation), nameof(UnlockMapLocation.Play))]
        private static void RevealAgain(UnlockMapLocation __instance)
        {
            if (IsClient && Together && !Known.Contains(__instance.Location)) DataManager.Instance.DiscoveredLocations.Remove(__instance.Location);
        }

        // ---------------- PASSING REMARKS ----------------

        // How often somebody has spoken differs between the machines, so everybody keeps to one line per room.
        [HarmonyPrefix, HarmonyPatch(typeof(SimpleBark), nameof(SimpleBark.Show))]
        private static void SameLine(SimpleBark __instance, ref int ___RandomBark)
        {
            if (RoomLayout.Active && __instance.Entries.Count > 0)
                ___RandomBark = (RoomLayout.SeedOf(__instance) & int.MaxValue) % __instance.Entries.Count;
        }
    }
}
