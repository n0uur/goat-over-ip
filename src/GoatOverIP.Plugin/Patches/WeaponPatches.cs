using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class WeaponPatches
    {
        private static WeaponSyncService Sync => Plugin.Runtime?.WeaponSync;

        private static IEnumerator Nothing()
        {
            yield break;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), "OnEnable")]
        private static void Podium_OnEnable(Interaction_WeaponSelectionPodium __instance) => Sync?.OnPodiumEnabled(__instance);

        // A Random podium settles on a kind here, and a Curse one deletes itself when spells are locked. The host's kind arrives later.
        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), nameof(Interaction_WeaponSelectionPodium.OnEnableInteraction))]
        private static void Podium_OnEnableInteraction(Interaction_WeaponSelectionPodium __instance)
        {
            if (Sync?.HostRollsOffers == true && __instance.Type == Interaction_WeaponSelectionPodium.Types.Random)
            {
                __instance.Type = Interaction_WeaponSelectionPodium.Types.Weapon;
            }
        }

        // Rolling locally gives each player different weapons and advances the run's weapon levels twice.
        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), "SetItem")]
        private static bool Podium_SetItem(Interaction_WeaponSelectionPodium __instance, ref IEnumerator __result)
        {
            if (Sync?.HostRollsOffers != true) return true;
            if (__instance.TypeOfWeapon == EquipmentType.None && __instance.TypeOfRelic == RelicType.None)
            {
                __instance.IconSpriteRenderer.enabled = false;
            }
            __result = Nothing();
            return false;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), nameof(Interaction_WeaponSelectionPodium.GetLabel))]
        private static void Podium_GetLabel(Interaction_WeaponSelectionPodium __instance)
        {
            if (Sync?.IsPodiumBlocked(__instance) != true) return;
            __instance.Label = string.Empty;
            __instance.Interactable = false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), nameof(Interaction_WeaponSelectionPodium.OnSecondaryInteract))]
        private static bool Podium_OnSecondaryInteract(Interaction_WeaponSelectionPodium __instance) =>
            Sync?.BeginPodiumReroll(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), "PlayerShowWeaponRoutine")]
        private static bool Podium_ShowWeapon(Interaction_WeaponSelectionPodium __instance, ref IEnumerator __result) =>
            RunPickupRoutine(__instance, ref __result);

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), "PlayerShowCurseRoutine")]
        private static bool Podium_ShowCurse(Interaction_WeaponSelectionPodium __instance, ref IEnumerator __result) =>
            RunPickupRoutine(__instance, ref __result);

        private static bool RunPickupRoutine(Interaction_WeaponSelectionPodium podium, ref IEnumerator result)
        {
            WeaponSyncService sync = Sync;
            if (sync == null || !sync.IsReplayingPartner) return true;
            sync.ReplayPickup(podium);
            result = Nothing();
            return false;
        }

        // The partner equips the relic in their own game; their loadout brings it to this avatar.
        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), nameof(PlayerRelic.EquipRelic))]
        private static bool Relic_EquipRelic() => Sync?.IsReplayingPartner != true;

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_WeaponSelectionPodium), "GetAllPlayersWearingWeapons")]
        private static void Podium_GetAllPlayersWearingWeapons(ref bool __result)
        {
            if (__result) __result = Sync?.ConfirmEveryoneArmed() ?? true;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_WeaponPickUp), nameof(Interaction_WeaponPickUp.SetWeapon))]
        private static void Drop_SetWeapon(Interaction_WeaponPickUp __instance) => Sync?.OnDropCreated(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponPickUp), nameof(Interaction_WeaponPickUp.OnInteract))]
        private static bool Drop_OnInteract(Interaction_WeaponPickUp __instance) =>
            Sync?.BeginDropInteract(__instance, recycle: false) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_WeaponPickUp), nameof(Interaction_WeaponPickUp.OnSecondaryInteract))]
        private static bool Drop_OnSecondaryInteract(Interaction_WeaponPickUp __instance) =>
            Sync?.BeginDropInteract(__instance, recycle: true) ?? true;
    }

    // Subclasses act after base.OnInteract returns, so their overrides have to be stopped as well.
    [HarmonyPatch]
    internal static class WeaponPodiumInteractPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(Interaction_WeaponSelectionPodium), nameof(Interaction_WeaponSelectionPodium.OnInteract));
            yield return AccessTools.DeclaredMethod(typeof(Interaction_WeaponChoice), nameof(Interaction_WeaponChoice.OnInteract));
            yield return AccessTools.DeclaredMethod(typeof(Interaction_WeaponChoiceChest), nameof(Interaction_WeaponChoiceChest.OnInteract));
        }

        private static bool Prefix(Interaction_WeaponSelectionPodium __instance, out bool __state)
        {
            __state = false;
            return Plugin.Runtime?.WeaponSync?.BeginPodiumInteract(__instance, out __state) ?? true;
        }

        private static void Finalizer(Interaction_WeaponSelectionPodium __instance, bool __state)
        {
            if (__state) Plugin.Runtime.WeaponSync.EndPodiumInteract(__instance);
        }
    }
}
