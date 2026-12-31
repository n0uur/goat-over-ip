using GoatOverIP.Core.Net;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // Hits, ailments, curses, knockouts and revives. The decisions live in CombatSyncService.
    [HarmonyPatch]
    public static class CombatPatches
    {
        private static CombatSyncService Sync => Plugin.Runtime?.CombatSync;

        // ---------------- DAMAGE ----------------

        [HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static class DealDamagePatch
        {
            private static bool Prefix(Health __instance, float Damage, GameObject Attacker, Vector3 AttackLocation, Health.AttackTypes AttackType,
                bool dealDamageImmediately, Health.AttackFlags AttackFlags, ref bool __result, out CombatSyncService.DamageState __state)
            {
                __state = default;
                return Sync?.BeforeDamage(__instance, Damage, Attacker, AttackLocation, AttackType, dealDamageImmediately, AttackFlags,
                    ref __result, out __state) ?? true;
            }

            private static void Postfix(Health __instance, float Damage, GameObject Attacker, Vector3 AttackLocation, Health.AttackTypes AttackType,
                bool dealDamageImmediately, Health.AttackFlags AttackFlags, bool __result, CombatSyncService.DamageState __state)
            {
                if (__state.Entered)
                    Sync?.AfterDamage(__instance, Damage, Attacker, AttackLocation, AttackType, dealDamageImmediately, AttackFlags, __result, __state);
            }

            private static void Finalizer(CombatSyncService.DamageState __state)
            {
                if (__state.Entered) Sync?.LeaveDamage(__state);
            }
        }

        // Ailment ticks and hits that wait out the parry window.
        [HarmonyPatch(typeof(Health), "Update")]
        private static class HealthUpdatePatch
        {
            private static bool Prefix(Health __instance) => Sync?.BeforeHealthUpdate(__instance) ?? true;
            private static void Finalizer() => Sync?.AfterHealthUpdate();
        }

        [HarmonyPrefix, HarmonyPatch(typeof(LightningStrikeAbility), nameof(LightningStrikeAbility.Play))]
        private static void LightningStrike(LightningStrikeAbility __instance) => Sync?.OnStrike(__instance);

        // ---------------- AILMENTS ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddPoison))]
        private static bool AddPoison(Health __instance, float duration) => Sync?.BeforeAilment(__instance, EnemyAilments.Poison, duration) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddBurn))]
        private static bool AddBurn(Health __instance, float duration) => Sync?.BeforeAilment(__instance, EnemyAilments.Burn, duration) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddIce))]
        private static bool AddIce(Health __instance, float duration) => Sync?.BeforeAilment(__instance, EnemyAilments.Ice, duration) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddFreezeTime))]
        private static bool AddFreezeTime(Health __instance, float duration) => Sync?.BeforeAilment(__instance, EnemyAilments.Frozen, duration) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddCharm))]
        private static bool AddCharm(Health __instance) => Sync?.BeforeAilment(__instance, EnemyAilments.Charm, -1f) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Health), nameof(Health.AddElectrified))]
        private static bool AddElectrified(Health __instance) => Sync?.BeforeAilment(__instance, EnemyAilments.Electrified, -1f) ?? true;

        // ---------------- CURSES ----------------

        [HarmonyPatch(typeof(PlayerSpells), nameof(PlayerSpells.CastSpell))]
        private static class CastSpellPatch
        {
            // The cast uses the charge up.
            private static void Prefix(float ___chargeTimer, out float __state) => __state = ___chargeTimer;

            private static void Postfix(PlayerSpells __instance, bool smallScale, bool isFromFamiliar, float __state) =>
                Sync?.OnCurseCast(__instance, __state, smallScale, isFromFamiliar);
        }

        [HarmonyPatch(typeof(PlayerWeapon), "DoBlunderbussAttack")]
        private static class GunPatch
        {
            private static void Prefix(PlayerWeapon __instance, out float __state) => __state = CombatSyncService.BulletsOf(__instance.playerFarming);

            private static void Postfix(PlayerWeapon __instance, float power, Vector3 scale, Health.AttackTypes attackType, bool heavy, float __state) =>
                Sync?.OnShot(__instance.playerFarming, __state, power, scale, attackType, heavy);
        }

        [HarmonyPatch(typeof(PoisonBomb), "BombLanded")]
        private static class GoopPoolPatch
        {
            private static void Prefix(PoisonBomb __instance, out UnityEngine.Random.State? __state)
            {
                __state = null;
                if (!CurseDice.TryGet(__instance, out int seed)) return;
                __state = UnityEngine.Random.state;
                UnityEngine.Random.InitState(seed);
            }

            private static void Finalizer(UnityEngine.Random.State? __state)
            {
                if (__state.HasValue) UnityEngine.Random.state = __state.Value;
            }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerFleeceManager), nameof(PlayerFleeceManager.IncrementDamageModifier))]
        private static bool FleeceKill() => FleeceBonus.BeforeKillCounts();

        [HarmonyPostfix, HarmonyPatch(typeof(PlayerFleeceManager), nameof(PlayerFleeceManager.ResetDamageModifier))]
        private static void FleeceHit() => FleeceBonus.OnLost();

        [HarmonyPostfix, HarmonyPatch(typeof(AudioManager), nameof(AudioManager.PlayMusic), typeof(string), typeof(bool))]
        private static void Music(string soundPath) => Sync?.OnMusic(soundPath);

        // ---------------- KNOCKOUT AND REVIVE ----------------

        [HarmonyPatch(typeof(PlayerController), "OnDie")]
        private static class PlayerDeathPatch
        {
            private static void Prefix(PlayerFarming ___playerFarming, out bool? __state) => __state = Sync?.BeforePlayerDeath(___playerFarming);
            private static void Finalizer(PlayerFarming ___playerFarming, bool? __state) => Sync?.AfterPlayerDeath(___playerFarming, __state);
        }

        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.KnockOutPlayer))]
        private static class KnockOutPatch
        {
            private static void Prefix(PlayerFarming playerFarming, out bool __state) => __state = !playerFarming.IsKnockedOut;

            private static void Postfix(PlayerFarming playerFarming, bool __state)
            {
                if (__state) Sync?.OnLocalPlayerKnockedOut(playerFarming);
            }
        }

        // Native restores the front view for somebody who stands looking away, so after a revive they never turn their back again.
        [HarmonyPostfix, HarmonyPatch(typeof(PlayerController), nameof(PlayerController.ResetSpecificMovementAnimations))]
        private static void RestoreNorthIdle(PlayerFarming ___playerFarming)
        {
            if (Plugin.Runtime?.Session?.IsActive != true || ___playerFarming?.simpleSpineAnimator == null) return;
            Spine.Unity.AnimationReferenceAsset away = ___playerFarming.simpleSpineAnimator.GetAnimationReference("idle-up");
            if (away != null) ___playerFarming.simpleSpineAnimator.NorthIdle = away;
        }

        // Interaction_CoopRevive also returns when the payment failed. Only the actual wake is a revive.
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.WakeKnockedOutPlayer))]
        private static class WakePatch
        {
            private static bool Prefix(PlayerFarming playerFarming, out bool __state)
            {
                __state = playerFarming.IsKnockedOut;
                return Sync?.BeforeWake() ?? true;
            }

            private static void Postfix(PlayerFarming playerFarming, PlayerFarming playerWhoIsReviving, float wakeUpHealth, bool __state)
            {
                if (__state && !playerFarming.IsKnockedOut) Sync?.AfterWake(playerFarming, playerWhoIsReviving, wakeUpHealth);
            }
        }
    }
}
