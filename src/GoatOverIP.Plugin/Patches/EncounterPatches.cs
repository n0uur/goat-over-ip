using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using FMOD.Studio;
using HarmonyLib;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace GoatOverIP.Plugin.Patches
{
    // Enemy brains: where they run, what they create and call, and the waves they come in.
    [HarmonyPatch]
    public static class EncounterPatches
    {
        private const string TurretArrow = "Assets/Prefabs/Enemies/Weapons/ArrowTurrets.prefab";

        private static EncounterSyncService Sync => Plugin.Runtime?.EncounterSync;
        private static bool Following => Sync?.Following == true;

        // ---------------- BRAINS ----------------

        [HarmonyPatch]
        private static class BrainUpdatePatch
        {
            private static IEnumerable<MethodBase> TargetMethods() => EncounterContext.BrainUpdates();

            private static bool Prefix(MonoBehaviour __instance, out EncounterContext.Scope? __state)
            {
                __state = null;
                EncounterSyncService sync = Sync;
                if (sync == null) return true;
                bool runs = sync.BeforeBrainUpdate(__instance, out bool thinking);
                if (thinking) __state = EncounterContext.Brain();
                return runs;
            }

            private static void Finalizer(EncounterContext.Scope? __state) => __state?.Dispose();
        }

        [HarmonyPrefix, HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), typeof(IEnumerator))]
        private static bool StartCoroutine(MonoBehaviour __instance, ref IEnumerator routine, ref Coroutine __result)
        {
            EncounterSyncService sync = Sync;
            if (sync == null || __instance == null || sync.BeforeCoroutine(__instance, ref routine)) return true;
            __result = null;
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopCoroutine), typeof(IEnumerator))]
        private static void StopEnumerator(ref IEnumerator routine) => routine = EncounterContext.WrapperOf(routine);

        // A routine that was never started on the client leaves its owner without a handle.
        [HarmonyPrefix, HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopCoroutine), typeof(Coroutine))]
        private static bool StopCoroutine(Coroutine routine) => routine != null || !Following;

        // Attack code hangs on animation events.
        [HarmonyPatch]
        private static class SpineEventPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (string name in new[] { "OnStart", "OnInterrupt", "OnEnd", "OnDispose", "OnComplete", "OnEvent" })
                    yield return AccessTools.DeclaredMethod(typeof(Spine.AnimationState), name);
            }

            private static bool Prefix(Spine.AnimationState __instance, out EncounterContext.Scope? __state)
            {
                __state = EncounterSyncService.IsThinking(__instance) ? EncounterContext.Brain() : (EncounterContext.Scope?)null;
                return !EncounterSyncService.IsSilenced(__instance);
            }

            private static void Finalizer(EncounterContext.Scope? __state) => __state?.Dispose();
        }

        // ---------------- WHAT BRAINS CREATE ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn), typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion),
            typeof(bool), typeof(bool))]
        private static void PoolSpawn(GameObject prefab, GameObject __result) => OnCreated(prefab, __result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UnityEngine.Object), nameof(UnityEngine.Object.Instantiate), typeof(UnityEngine.Object), typeof(Vector3), typeof(Quaternion))]
        private static void InstantiateAt(UnityEngine.Object original, UnityEngine.Object __result) => OnCreated(original, __result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UnityEngine.Object), nameof(UnityEngine.Object.Instantiate), typeof(UnityEngine.Object), typeof(Vector3), typeof(Quaternion), typeof(Transform))]
        private static void InstantiateAtUnder(UnityEngine.Object original, UnityEngine.Object __result) => OnCreated(original, __result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UnityEngine.Object), nameof(UnityEngine.Object.Instantiate), typeof(UnityEngine.Object), typeof(Transform), typeof(bool))]
        private static void InstantiateUnder(UnityEngine.Object original, UnityEngine.Object __result) => OnCreated(original, __result);

        private static void OnCreated(UnityEngine.Object original, UnityEngine.Object clone)
        {
            if (EncounterContext.BrainRunning) Sync?.Mirror.OnCreated(original, clone);
            else
            {
                Plugin.Runtime?.CombatSync?.OnCreated(clone);
                Plugin.Runtime?.SplitLocationSync?.Ceremonies?.Things?.OnCreated(clone);
            }
        }

        // The loaded object is configured in a callback, long after the brain has gone on.
        [HarmonyPatch]
        private static class AddressablesPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() =>
                AccessTools.GetDeclaredMethods(typeof(Addressables_wrapper)).FindAll(method => method.Name == nameof(Addressables_wrapper.InstantiateAsync));

            private static void Prefix(ref Action<AsyncOperationHandle<GameObject>> callback)
            {
                if (!EncounterContext.BrainRunning) return;
                Action<AsyncOperationHandle<GameObject>> native = callback;
                callback = handle =>
                {
                    using (EncounterContext.Brain())
                    {
                        GameObject clone = handle.Result;
                        if (clone != null)
                        {
                            GameObject prefab = EncounterPrefabs.Find(EncounterValues.PlainName(clone.name));
                            OnCreated(prefab != null ? prefab : clone, clone);
                        }
                        native?.Invoke(handle);
                    }
                };
            }
        }

        // The first volley of a session waits for its prefab and would be fired outside the brain that ordered it.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Projectile), nameof(Projectile.CreateProjectiles), typeof(int), typeof(Health), typeof(Vector3), typeof(bool))]
        private static void CreateSimpleProjectiles(List<AsyncOperationHandle<GameObject>> ___loadedAddressableAssets)
        {
            if (EncounterContext.BrainRunning && Projectile.projectilePrefab == null) Projectile.projectilePrefab = LoadTurretArrow(___loadedAddressableAssets);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Projectile), nameof(Projectile.CreateProjectiles), typeof(int), typeof(Health), typeof(Vector3), typeof(float), typeof(float),
            typeof(float), typeof(bool), typeof(Action<List<Projectile>>))]
        private static void CreateProjectiles(ref GameObject ___loadedArrow, List<AsyncOperationHandle<GameObject>> ___loadedAddressableAssets)
        {
            if (EncounterContext.BrainRunning && ___loadedArrow == null) ___loadedArrow = LoadTurretArrow(___loadedAddressableAssets);
        }

        private static GameObject LoadTurretArrow(List<AsyncOperationHandle<GameObject>> loaded)
        {
            AsyncOperationHandle<GameObject> handle = Addressables.LoadAssetAsync<GameObject>(TurretArrow);
            loaded.Add(handle);
            return handle.WaitForCompletion();
        }

        // ---------------- WHAT BRAINS CALL ----------------

        [HarmonyPatch]
        private static class CallPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() => EncounterCalls.All(creators: false);

            private static void Prefix(MethodBase __originalMethod, object __instance, object[] __args, out EncounterContext.Scope? __state)
            {
                __state = null;
                if (EncounterContext.BrainRunning && Sync?.Mirror.OnCall(__originalMethod, __instance, __args, out _) == true)
                    __state = EncounterContext.Unmirrored();
            }

            private static void Finalizer(EncounterContext.Scope? __state) => __state?.Dispose();
        }

        // Factories: what they return is known on both machines under one id.
        [HarmonyPatch]
        private static class FactoryPatch
        {
            internal struct Call
            {
                public EncounterContext.Scope? Scope;
                public int ResultId;
            }

            private static IEnumerable<MethodBase> TargetMethods() => EncounterCalls.All(creators: true);

            private static void Prefix(MethodBase __originalMethod, object __instance, object[] __args, out Call __state)
            {
                __state = default;
                if (EncounterContext.BrainRunning && Sync?.Mirror.OnCall(__originalMethod, __instance, __args, out __state.ResultId) == true)
                    __state.Scope = EncounterContext.Unmirrored();
            }

            private static void Postfix(UnityEngine.Object __result, Call __state)
            {
                if (__state.ResultId != 0) Sync?.Mirror.OnCallResult(__state.ResultId, __result);
            }

            private static void Finalizer(Call __state) => __state.Scope?.Dispose();
        }

        [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.CreateLoop), typeof(string), typeof(GameObject), typeof(bool), typeof(bool))]
        private static void CreateLoopOn(string soundPath, GameObject go, bool playLoop, EventInstance __result)
        {
            if (EncounterContext.BrainRunning) Sync?.Mirror.OnLoopCreated(soundPath, go, playLoop, __result);
        }

        [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.CreateLoop), typeof(string), typeof(bool), typeof(bool))]
        private static void CreateLoop(string soundPath, bool playLoop, EventInstance __result)
        {
            if (EncounterContext.BrainRunning) Sync?.Mirror.OnLoopCreated(soundPath, null, playLoop, __result);
        }

        [HarmonyPrefix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.StopLoop))]
        private static void StopLoop(EventInstance instance) => Sync?.Mirror.OnLoopStopped(instance);

        // ---------------- SPAWNS AND WAVES ----------------

        [HarmonyPostfix, HarmonyPatch(typeof(EnemySpawner), nameof(EnemySpawner.Init))]
        private static void SpawnerInit(GameObject g) => Sync?.OnSpawnerStarted(g);

        [HarmonyPostfix, HarmonyPatch(typeof(EnemySpawner), nameof(EnemySpawner.InitAndInstantiate))]
        private static void SpawnerInstantiate(GameObject __result) => Sync?.OnSpawnerStarted(__result);

        // A modifier is drawn from UnityEngine.Random. The client gets the host's with the enemy.
        [HarmonyPrefix, HarmonyPatch(typeof(EnemyModifier), nameof(EnemyModifier.GetModifier), typeof(float))]
        private static bool DrawModifier(float increaseChance, ref EnemyModifier __result)
        {
            if (!Following || increaseChance >= 1f || EnemyModifier.ForceModifiers) return true;
            __result = null;
            return false;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(EnemyRoundsBase), nameof(EnemyRoundsBase.RoundStarted))]
        private static void RoundStarted(EnemyRoundsBase __instance, int round, int totalRounds) => Sync?.OnRoundStarted(__instance, round, totalRounds);

        [HarmonyPostfix, HarmonyPatch(typeof(EnemyRoundsBase), "CompletedRounds")]
        private static void RoundsCompleted(EnemyRoundsBase __instance) => Sync?.OnRoundsCompleted(__instance);

        // The client neither prepares nor counts the enemies of a wave.
        [HarmonyPatch]
        private static class WaveContentPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(EnemyRounds), nameof(EnemyRounds.AddEnemyToRound));
                yield return AccessTools.DeclaredMethod(typeof(EnemyRoundsRandom), nameof(EnemyRoundsRandom.AddEnemyToRound));
                yield return AccessTools.DeclaredMethod(typeof(EnemyRoundsRandom), nameof(EnemyRoundsRandom.PreloadEnemies));
            }

            private static bool Prefix() => !Following;
        }

        [HarmonyPatch]
        private static class BossChoicePatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(MiniBossManager), "Start");
                yield return AccessTools.DeclaredMethod(typeof(OtherMinibossManager), "Start");
            }

            private static void Postfix(MonoBehaviour __instance) => Sync?.OnBossChosen(__instance);
        }
    }
}
