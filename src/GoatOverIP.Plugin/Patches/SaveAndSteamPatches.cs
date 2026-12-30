using HarmonyLib;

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
