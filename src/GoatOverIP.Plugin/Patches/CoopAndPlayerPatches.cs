using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CoopAndPlayerPatches
    {
        // Prevent vanilla from auto-removing Goat because no 2nd local gamepad is connected.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.RemovePlayerFromMenu))]
        private static bool RemovePlayerFromMenu_Prefix()
        {
            if (Plugin.Runtime != null && Plugin.Runtime.Session.IsActive)
            {
                return false;
            }
            return true;
        }

        // In a sequence both machines run, the main player is the one the native co-op would take.
        private static bool SceneDecides => Plugin.Runtime.NativeSequencePlaying || Plugin.Runtime.CutsceneSync.InSharedCode;

        // Keep PlayerFarming.Instance pinned to our LOCAL player (Lamb on Host, Goat on Client).
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.ResetMainPlayer))]
        private static void ResetMainPlayer_Postfix()
        {
            if (_placingPlayers || Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || SceneDecides) return;
            PlayerFarming local = Plugin.Runtime.RemotePlayers?.LocalPlayer;
            if (local != null)
            {
                PlayerFarming.Instance = local;
            }
        }

        private static bool _placingPlayers;

        // Entering a room, native code puts its own player at the entrance and then moves everybody to the main player.
        // Both have to be the same one, or everybody ends up where the local player left the previous room.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMBiomeGeneration.BiomeGenerator), nameof(MMBiomeGeneration.BiomeGenerator.PlacePlayer))]
        private static void PlacePlayer_Prefix(MMBiomeGeneration.BiomeGenerator __instance, out bool __state)
        {
            __state = Plugin.Runtime != null && Plugin.Runtime.Session.IsActive && Plugin.Runtime.CrusadeSync.BeforeArrival(__instance);
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive) return;
            if (__instance.FirstArrival && __instance.DoFirstArrivalRoutine) CameraPatches.BeginWalkIn();
            if (PlayerFarming.players.Count == 0) return;
            _placingPlayers = true;
            // A walk begun in the previous room would go on in this one, from the new place along the old path.
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && player.GoToAndStopping) player.AbortGoTo(InvokeAbortCallback: false);
            PlayerFarming placed = __instance.Player != null ? __instance.Player.GetComponent<PlayerFarming>() : null;
            PlayerFarming.Instance = PlayerFarming.players[0];
            if (placed != null && placed != PlayerFarming.Instance) __instance.Player = PlayerFarming.Instance.gameObject;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(MMBiomeGeneration.BiomeGenerator), nameof(MMBiomeGeneration.BiomeGenerator.PlacePlayer))]
        private static void PlacePlayer_Finalizer(MMBiomeGeneration.BiomeGenerator __instance, bool __state)
        {
            if (__state) Plugin.Runtime.CrusadeSync.AfterArrival(__instance);
            if (!_placingPlayers) return;
            _placingPlayers = false;
            ResetMainPlayer_Postfix();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.SetMainPlayer), typeof(PlayerFarming))]
        private static bool SetMainPlayer_PlayerFarming_Prefix(PlayerFarming playerFarming)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || SceneDecides) return true;
            if (Plugin.Runtime.RemotePlayers.IsRemotePlayer(playerFarming))
            {
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.SetMainPlayer), typeof(StateMachine))]
        private static bool SetMainPlayer_State_Prefix(StateMachine state)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || state == null || SceneDecides) return true;
            PlayerFarming pf = state.GetComponent<PlayerFarming>();
            if (pf != null && Plugin.Runtime.RemotePlayers.IsRemotePlayer(pf))
            {
                return false;
            }
            return true;
        }

        // Stop local PlayerController.Update from fighting network interpolation on the remote avatar.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerController), "Update")]
        private static bool PlayerController_Update_Prefix(PlayerController __instance)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || __instance == null)
            {
                return true;
            }

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null && Plugin.Runtime.RemotePlayers.IsRemotePlayer(pf) && !pf.GoToAndStopping)
            {
                return false;
            }

            return true;
        }

        // The partner aims and casts on their own machine. Here the timer of the cast never runs, so the native code would end it
        // in every frame, and every state packet would begin it again.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerSpells), "Update")]
        private static bool PlayerSpells_Update_Prefix(PlayerSpells __instance) =>
            Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || __instance.playerFarming == null ||
            !Plugin.Runtime.RemotePlayers.IsRemotePlayer(__instance.playerFarming);

        // Stop remote player's Interactor from popping prompts or reading input.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interactor), "Update")]
        private static bool Interactor_Update_Prefix(Interactor __instance)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || __instance == null)
            {
                return true;
            }

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null && Plugin.Runtime.RemotePlayers.IsRemotePlayer(pf))
            {
                return false;
            }

            return true;
        }
    }
}
