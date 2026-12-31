using System;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Outside the cult and crusades everybody travels alone. The game walks every player in from the entrance all the same, also one who
    // has been there for a while. Only whoever arrives walks here; the partner is where their own game says.
    internal static class HubArrival
    {
        private static bool _walking;
        private static Action _lambArrived;

        private static bool Online => Plugin.Runtime?.Session?.IsActive == true && (Plugin.Runtime.Session.IsClient || Plugin.Runtime.Session.HasRemotePlayers);

        internal static bool IsHub => !CutsceneSyncService.AtHome && PlayerFarming.Location != FollowerLocation.None && !HomeComing.IsRun(PlayerFarming.Location);

        /// <summary>The scene around that walk is this player's own.</summary>
        internal static bool IsWalkIn(string owner) => (owner == nameof(HubManager) || owner == nameof(MMBiomeGeneration.BiomeGenerator)) && IsHub;

        internal static void Begin() => _walking = Online && IsHub;
        internal static void End() => _walking = false;

        /// <summary>False when the game is about to walk the partner's avatar in.</summary>
        internal static bool MayWalk(PlayerFarming player, ref Action arrived)
        {
            if (!_walking) return true;
            if (player.isLamb == Plugin.Runtime.Session.LocalIsLamb)
            {
                // Where the entrance is like that of a dungeon, only the Lamb getting there ends the scene.
                arrived += _lambArrived;
                _lambArrived = null;
                return true;
            }
            _lambArrived = player.isLamb ? arrived : null;
            Plugin.Runtime.RemotePlayers.PutWhereTheyAre(player);
            return false;
        }

        /// <summary>The game has just put everybody at the entrance.</summary>
        internal static void AfterPlacing()
        {
            if (!Online || !IsHub) return;
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && player.isLamb != Plugin.Runtime.Session.LocalIsLamb) Plugin.Runtime.RemotePlayers.PutWhereTheyAre(player);
        }
    }
}
