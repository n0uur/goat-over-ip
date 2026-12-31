using System.Collections;
using System.IO;
using FMOD;
using HarmonyLib;
using I2.Loc;
using MMTools;
using src.Utilities;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class DualInstancePatches
    {
        // FMOD has its own output device independent of Unity's -noaudio option.
        [HarmonyPrefix, HarmonyPatch(typeof(FMODUnity.Platform), nameof(FMODUnity.Platform.GetOutputType))]
        private static bool SelectOutput(ref OUTPUTTYPE __result)
        {
            if (Plugin.Options?.Muted != true) return true;
            __result = OUTPUTTYPE.NOSOUND;
            AudioListener.volume = 0;
            Plugin.Log.Info("FMOD output: NOSOUND");
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.SetMasterBusVolume))]
        private static void SilenceMaster(ref float volume)
        {
            if (Plugin.Options?.Muted == true) volume = 0;
        }

        // Automated launches go straight to the menu instead of playing 20 seconds of logos.
        [HarmonyPostfix, HarmonyPatch(typeof(LoadMainMenu), "RunSplashScreens")]
        private static void SkipLogos(ref IEnumerator __result)
        {
            if (Plugin.Options?.AutoStart == true) __result = OpenMenu();
        }

        // The game's own setting is fullscreen on the main display. A launch that says where its window belongs never gets there.
        [HarmonyPrefix, HarmonyPatch(typeof(ScreenUtilities), nameof(ScreenUtilities.ApplyScreenSettings))]
        private static bool StayInWindow()
        {
            if (Plugin.Options?.HasWindowRect != true) return true;
            if (SettingsManager.Settings != null) ScreenUtilities.ApplyVSyncSettings();
            return false;
        }

        private static IEnumerator OpenMenu()
        {
            yield return new WaitForEndOfFrame();
            LocalizationManager.SetupFonts();
            MMTransition.Play(MMTransition.TransitionType.ChangeSceneAutoResume, MMTransition.Effect.BlackFade, "Main Menu", 1f, "", null);
        }

        // Both vanilla processes otherwise open the same exclusive StreamWriter.
        [HarmonyPostfix, HarmonyPatch(typeof(MMLogger), nameof(MMLogger.GetFileDirectory))]
        private static void SeparateLog(ref string __result)
        {
            if (Plugin.Options?.HasWindowRect == true && !string.IsNullOrEmpty(Plugin.Options.LogDirectory))
                __result = Path.Combine(Plugin.Options.LogDirectory, $"MMLog-{Plugin.Options.AutoRole}.log");
        }
    }
}
