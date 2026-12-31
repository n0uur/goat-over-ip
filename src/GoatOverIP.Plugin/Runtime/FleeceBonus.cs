using HarmonyLib;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The Golden Fleece makes both players stronger with every kill, until one of them is hit. It is one number for both. Enemies die on
    // the host, whoever kills them, so the host counts and the client takes over the result.
    internal static class FleeceBonus
    {
        private const int Golden = (int)PlayerFleeceManager.FleeceType.Gold;
        private const float Repeat = 1f;

        private static readonly AccessTools.FieldRef<float> Bonus =
            AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(typeof(PlayerFleeceManager), "damageMultiplier"));
        private static float _sent = float.NaN, _nextSend;

        private static bool Shared(out MultiplayerRuntime runtime)
        {
            runtime = Plugin.Runtime;
            return DataManager.Instance != null && DataManager.Instance.PlayerFleece == Golden && EncounterSyncService.InDungeon &&
                runtime?.Session?.IsActive == true && runtime.Session.HasRemotePlayers;
        }

        /// <summary>False on the client: the host has counted this kill.</summary>
        internal static bool BeforeKillCounts() => !Shared(out MultiplayerRuntime runtime) || runtime.Session.IsHost;

        // A crusade also begins with this, and whoever joins one late must not take the bonus away.
        internal static void OnLost()
        {
            if (Shared(out MultiplayerRuntime runtime) && runtime.Session.IsClient && !MMTransition.IsPlaying) runtime.CombatSync.SendFleeceLost();
        }

        internal static void Tick()
        {
            if (!Shared(out MultiplayerRuntime runtime) || !runtime.Session.IsHost)
            {
                _sent = float.NaN;
                return;
            }
            float bonus = Bonus();
            if (bonus == _sent && Time.unscaledTime < _nextSend) return;
            _sent = bonus;
            _nextSend = Time.unscaledTime + Repeat;
            runtime.CombatSync.SendFleeceBonus(bonus);
        }

        internal static void Receive(float bonus)
        {
            if (float.IsNaN(bonus) || bonus < 0f || Bonus() == bonus) return;
            Bonus() = bonus;
            PlayerFleeceManager.OnDamageMultiplierModified?.Invoke(bonus);
        }
    }
}
