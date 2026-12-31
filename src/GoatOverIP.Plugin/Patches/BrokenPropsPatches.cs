using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class BrokenPropsPatches
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            typeof(AudioManager).GetMethods().Where(method => method.Name == nameof(AudioManager.PlayOneShot) && method.ReturnType == typeof(void));

        private static bool Prefix() => !BrokenProps.IsSilent;
    }
}
