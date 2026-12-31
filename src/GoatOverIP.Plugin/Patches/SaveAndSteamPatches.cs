using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI.Rituals;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class SaveAndSteamPatches
    {
        // The downloaded world can outlive the connection. Only a different DataManager
        // (loading a local cult) should restore disk saves for this process.
        private static bool SaveAllowed() => Plugin.Runtime?.Session?.IsClient != true &&
            Plugin.Runtime?.SaveSync?.IsTemporaryCult != true;
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.Save), new System.Type[0])]
        private static bool Save_Prefix()
        {
            return SaveAllowed();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), "Saving")]
        private static bool Saving_Prefix()
        {
            return SaveAllowed();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.SaveMetaData))]
        private static bool SaveMetaData_Prefix()
        {
            return SaveAllowed();
        }

        // Whether a cult uses Woolhaven is up to the host, who owns it or not. A guest's game would decide that anew for the shared cult.
        private static bool DecidesDlc => Plugin.Runtime?.Session?.IsHost == true ||
            Plugin.Runtime?.Session?.IsClient != true && Plugin.Runtime?.SaveSync?.IsTemporaryCult != true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DataManager), nameof(DataManager.ActivateMajorDLC))]
        private static bool ActivateMajorDLC_Prefix(ref bool __result)
        {
            if (DecidesDlc && !Woolhaven.IsAside) return true;
            __result = false;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DataManager), nameof(DataManager.DeactivateWoolhavenDLC))]
        private static bool DeactivateWoolhavenDLC_Prefix() => DecidesDlc && !Woolhaven.IsAside;

        // Where Woolhaven begins.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_DLCShrine), nameof(Interaction_DLCShrine.OnInteract))]
        private static bool BeginWoolhaven_Prefix()
        {
            if (!Woolhaven.IsAside) return true;
            Plugin.Runtime.ShowToast("Woolhaven stays closed while one of you doesn't own it.");
            return false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(StructuresData), nameof(StructuresData.GetUnlocked))]
        private static void DecorationUnlocked_Postfix(StructureBrain.TYPES Types, ref bool __result)
        {
            if (__result && Woolhaven.Withholds(Types)) __result = false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIRitualsMenuController), nameof(UIRitualsMenuController.Show), typeof(UpgradeSystem.Type), typeof(bool), typeof(bool))]
        private static void RitualsMenu_Postfix(RectTransform ____dlcRitualsContent, RectTransform ____dlcRitualsDivider, GameObject ____dlcRitualsTitle)
        {
            if (!Woolhaven.ShowsRituals(Plugin.Runtime.SplitLocationSync.IsWatchingAltar) || !UpgradeSystem.UnlockedUpgrades.Exists(Ritual.MAJOR_DLC_RITUALS.Contains)) return;
            ____dlcRitualsContent.gameObject.SetActive(true);
            ____dlcRitualsDivider.gameObject.SetActive(true);
            ____dlcRitualsTitle.SetActive(true);
        }

        // Allow launching a 2nd local instance cleanly with --mp-no-steam without SteamAPI restart/conflicts.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SteamManager), "Awake")]
        private static bool SteamManager_Awake_Prefix()
        {
            if (Plugin.Options != null && Plugin.Options.DisableSteam)
            {
                Plugin.Log?.Info("Bypassing SteamManager.Awake (--mp-no-steam enabled for dual-instance testing).");
                return false;
            }
            return true;
        }
    }
}
