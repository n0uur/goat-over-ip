using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using src.UI.Overlays.SermonXPOverlay;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // The pieces of a sermon and of the menus at the altar that the partner has to see as well.
    [HarmonyPatch]
    internal static class CeremonyPatches
    {
        private static SermonShow Show => Plugin.Runtime?.SplitLocationSync?.Ceremonies?.Sermon;
        private static AltarWatch Altar => Plugin.Runtime?.SplitLocationSync?.Ceremonies?.Altar;

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.Show))]
        private static void Bar(UIDoctrineBar __instance, float __0, SermonCategory __1) => Show?.OnBar(__instance, __0, __1);

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.UpdateFirstBar))]
        private static void FirstBar(UIDoctrineBar __instance, float __0, float __1) => Show?.OnFirst(__instance, __0, __1);

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.UpdateSecondBar))]
        private static void SecondBar(UIDoctrineBar __instance, float __0, float __1) => Show?.OnSecond(__instance, __0, __1);

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.FlashBarRoutine))]
        private static void FlashBar(UIDoctrineBar __instance, float __0, float __1) => Show?.OnFlash(__instance, __0, __1);

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.Hide))]
        private static void HideBar(UIDoctrineBar __instance) => Show?.OnHideBar(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(UIDoctrineBar), nameof(UIDoctrineBar.SetIncreaseCounter))]
        private static void Counter(UIDoctrineBar __instance, int __0) => Show?.OnCounter(__instance, __0);

        [HarmonyPostfix, HarmonyPatch(typeof(UISermonXPOverlayController), nameof(UISermonXPOverlayController.Show), typeof(List<FollowerBrain>), typeof(bool))]
        private static void Heads(UISermonXPOverlayController __instance, List<FollowerBrain> __0) => Show?.OnHeads(__instance, __0);

        [HarmonyPostfix, HarmonyPatch(typeof(UISermonXPOverlayController), nameof(UISermonXPOverlayController.UpdateXPItem))]
        private static void Head(UISermonXPOverlayController __instance, FollowerBrain __0, int __1) => Show?.OnHead(__instance, __0, __1);

        [HarmonyPostfix, HarmonyPatch(typeof(SoulCustomTarget), nameof(SoulCustomTarget.Create), typeof(GameObject), typeof(Vector3), typeof(Color), typeof(Action), typeof(float),
            typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(string), typeof(string), typeof(bool))]
        private static void Orb(GameObject __0, Vector3 __1, Color __2, float __4, float __5) => Show?.OnOrb(__0, __1, __2, __4, __5);

        // ---------------- EFFECTS ----------------

        private static CeremonyEffects Effects => Plugin.Runtime?.SplitLocationSync?.Ceremonies?.Effects;

        [HarmonyPatch]
        private static class EffectPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() => CeremonyEffects.All;
            private static void Prefix(MethodBase __originalMethod, object[] __args)
            {
                CeremonyEffects.Enter();
                Effects?.OnCall(__originalMethod, __args);
            }

            private static void Finalizer() => CeremonyEffects.Leave();
        }

        [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.CreateLoop), typeof(string), typeof(GameObject), typeof(bool), typeof(bool))]
        private static void LoopOn(string soundPath, FMOD.Studio.EventInstance __result) => Effects?.OnLoop(soundPath, __result);

        [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.CreateLoop), typeof(string), typeof(bool), typeof(bool))]
        private static void Loop(string soundPath, FMOD.Studio.EventInstance __result) => Effects?.OnLoop(soundPath, __result);

        [HarmonyPatch]
        private static class CostumePatch
        {
            private static MethodBase TargetMethod() => Costumes.Method;
            private static void Postfix(object[] __args) => Costumes.Note(__args);
        }

        [HarmonyPrefix, HarmonyPatch(typeof(BiomeBaseManager), nameof(BiomeBaseManager.ActivateChurch), typeof(bool))]
        private static void ToTemple() => Plugin.Runtime?.SplitLocationSync?.Ceremonies?.OnBackInTemple();

        // Loaded objects arrive later, when nothing tells any more who asked for them.
        [HarmonyPatch]
        private static class LoadedPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (MethodInfo method in typeof(UnityEngine.AddressableAssets.Addressables).GetMethods(BindingFlags.Public | BindingFlags.Static))
                    if (method.Name == "InstantiateAsync") yield return method;
            }

            private static void Postfix(UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle<GameObject> __result)
            {
                CeremonyThings things = Plugin.Runtime?.SplitLocationSync?.Ceremonies?.Things;
                if (things != null && things.IsCreating()) __result.Completed += loaded => things.Add(loaded.Result);
            }
        }

        [HarmonyPostfix, HarmonyPatch(typeof(LocationManager), nameof(LocationManager.EnableBloodMoon))]
        private static void Blood(LocationManager __instance) => Effects?.OnMood(__instance, blood: true);

        [HarmonyPostfix, HarmonyPatch(typeof(LocationManager), nameof(LocationManager.EnableNudism))]
        private static void Nudism(LocationManager __instance) => Effects?.OnMood(__instance, blood: false);

        [HarmonyPrefix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.StopLoop))]
        private static void LoopEnd(FMOD.Studio.EventInstance instance) => Effects?.OnLoopEnd(instance);

        [HarmonyPrefix, HarmonyPatch(typeof(UICultUpgradeProgress), nameof(UICultUpgradeProgress.UpgradeSequence))]
        private static void Shine(UICultUpgradeProgress __instance)
        {
            if (UICultUpgradeProgress.showCultUpgradeProgressSequence) Altar?.OnShine(__instance);
        }

        // ---------------- HOLD TO CONFIRM ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(UIHoldInteraction), nameof(UIHoldInteraction.DoHoldInteraction))]
        private static bool Hold(UIHoldInteraction __instance, ref Action<float> __0, ref Action __1, ref IEnumerator __result) =>
            Altar?.BeforeHold(__instance, ref __0, ref __1, ref __result) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(UIHoldInteraction), nameof(UIHoldInteraction.DoHoldInteraction))]
        private static void HoldEnds(UIHoldInteraction __instance, ref IEnumerator __result) => Altar?.AfterHold(__instance, ref __result);

        [HarmonyPostfix, HarmonyPatch(typeof(UIUpgradeUnlockOverlayControllerBase), nameof(UIUpgradeUnlockOverlayControllerBase.Show), typeof(UpgradeTreeNode), typeof(bool))]
        private static void Confirm(UIUpgradeUnlockOverlayControllerBase __instance, UpgradeTreeNode __0) => Altar?.OnConfirm(__instance, __0);

        // Particles and the rising sound go by the button itself.
        [HarmonyPostfix, HarmonyPatch(typeof(RewiredUIInputSource), nameof(RewiredUIInputSource.GetAcceptButtonHeld))]
        private static void Held(ref bool __result) => __result |= AltarWatch.IsHeld;

        [HarmonyPostfix, HarmonyPatch(typeof(RewiredUIInputSource), nameof(RewiredUIInputSource.GetCancelButtonDown))]
        private static void Cancelled(ref bool __result) => __result |= AltarWatch.PartnerCancels;

        [HarmonyPostfix, HarmonyPatch(typeof(UIPlayerUpgradesMenuController), "FocusCardFleece")]
        private static void Customise(UIPlayerUpgradesMenuController __instance) => Altar?.OnCustomise(__instance);

        // The partner's controller is on another machine.
        [HarmonyPrefix, HarmonyPatch(typeof(MMVibrate), nameof(MMVibrate.RumbleContinuous), typeof(float), typeof(float), typeof(PlayerFarming))]
        private static bool Rumble(PlayerFarming __2) => __2 == null || __2.rewiredPlayer != null;

        [HarmonyPatch]
        private static class FocusCardPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (Type menu in new[] { typeof(UIPlayerUpgradesMenuController), typeof(UICultUpgradesMenuController) }) yield return AccessTools.Method(menu, "FocusCard");
            }

            private static void Postfix(UIMenuBase __instance, RectTransform __0) => Altar?.OnFocusCard(__instance, __0);
        }
    }
}
