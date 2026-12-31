using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // A goop bomb strews its pool with dice when it lands. What stands in it is hurt by the host's, so both have to be the same.
    // Both machines know how the bomb was aimed, and that decides the dice.
    internal static class CurseDice
    {
        private static readonly Func<PlayerSpells, Transform> SpellParent = AccessTools.MethodDelegate<Func<PlayerSpells, Transform>>(
            AccessTools.PropertyGetter(typeof(PlayerSpells), "spellParent"));
        private static readonly ConditionalWeakTable<PoisonBomb, object> Seeds = new ConditionalWeakTable<PoisonBomb, object>();

        internal static int SeedOf(float angle, Vector3 target)
        {
            unchecked
            {
                int seed = 17;
                foreach (float value in new[] { angle, target.x, target.y, target.z }) seed = seed * 486187739 + BitConverter.SingleToInt32Bits(value);
                return seed;
            }
        }

        /// <summary>Right after a cast, on either machine, with the numbers that went over the network.</summary>
        public static void Mark(PlayerSpells spells, float angle, Vector3 target)
        {
            Transform parent = SpellParent(spells);
            if (parent == null) return;
            foreach (PoisonBomb bomb in parent.GetComponentsInChildren<PoisonBomb>())
                if (!Seeds.TryGetValue(bomb, out _)) Seeds.Add(bomb, SeedOf(angle, target));
        }

        internal static bool TryGet(PoisonBomb bomb, out int seed)
        {
            bool known = Seeds.TryGetValue(bomb, out object value);
            seed = known ? (int)value : 0;
            return known;
        }
    }
}
