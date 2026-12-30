using System.IO;
using FMOD;
using HarmonyLib;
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

        // Both vanilla processes otherwise open the same exclusive StreamWriter.
        [HarmonyPostfix, HarmonyPatch(typeof(MMLogger), nameof(MMLogger.GetFileDirectory))]
        private static void SeparateLog(ref string __result)
        {
            if (Plugin.Options?.HasWindowRect == true && !string.IsNullOrEmpty(Plugin.Options.LogDirectory))
                __result = Path.Combine(Plugin.Options.LogDirectory, $"MMLog-{Plugin.Options.AutoRole}.log");
        }
    }
}
