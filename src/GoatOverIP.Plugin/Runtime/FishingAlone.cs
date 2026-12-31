using System;
using System.Collections.Generic;
using GoatOverIP.Core.Session;

namespace GoatOverIP.Plugin.Runtime
{
    // In local co-op both players fish together, and nothing happens until both have cast. The partner's button never arrives here.
    // So each player fishes on their own machine, alone as far as the game can tell, both at the same time if they like.
    internal static class FishingAlone
    {
        internal struct Company
        {
            internal List<PlayerFarming> Players;
            internal int Count;
        }

        private static readonly List<PlayerFarming> Me = new List<PlayerFarming>(1);

        /// <summary>The game's list of players holds only this one right now.</summary>
        internal static bool Active { get; private set; }

        internal static Company Begin()
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            if (Active || runtime?.Session?.IsActive != true || runtime.Session.Phase != ConnectionPhase.InGame) return default;
            PlayerFarming local = runtime.RemotePlayers.LocalPlayer;
            if (local == null || local.isLamb != runtime.Session.LocalIsLamb) return default;
            var before = new Company { Players = PlayerFarming.players, Count = PlayerFarming.playersCount };
            Me.Clear();
            Me.Add(local);
            PlayerFarming.players = Me;
            PlayerFarming.playersCount = 1;
            Active = true;
            return before;
        }

        internal static void End(Company before)
        {
            if (before.Players == null) return;
            PlayerFarming.players = before.Players;
            PlayerFarming.playersCount = before.Count;
            Active = false;
        }
    }
}
