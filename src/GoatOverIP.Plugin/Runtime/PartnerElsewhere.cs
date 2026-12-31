using System.Collections.Generic;
using GoatOverIP.Core.Session;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Native walks every player into a new place, also one who is not coming along. The avatar has to finish that walk, because the
    // scene waits for it, but nobody has to see it.
    internal sealed class PartnerElsewhere
    {
        private static readonly int FirstPlayer = Shader.PropertyToID("_GlobalFirstPlayerPos"), SecondPlayer = Shader.PropertyToID("_GlobalSecondPlayerPos"),
            PlayerPosition = Shader.PropertyToID("_PlayerPosition");

        private readonly MultiplayerRuntime _runtime;
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private PlayerFarming _avatar;

        public PartnerElsewhere(MultiplayerRuntime runtime) => _runtime = runtime;

        internal bool IsHiding => _avatar != null;

        /// <summary>After everything else that moved this frame.</summary>
        public void LateTick()
        {
            PlayerFarming local = null, partner = null;
            SessionState session = _runtime.Session;
            bool online = session != null && session.IsActive && session.Phase == ConnectionPhase.InGame && (session.IsClient || session.HasRemotePlayers);
            if (online && PlayerFarming.players != null)
                foreach (PlayerFarming player in PlayerFarming.players)
                {
                    if (player == null) continue;
                    if (player.isLamb == session.LocalIsLamb) local = player;
                    else partner = player;
                }

            // Shaders fade things by the nearest of two players who share a screen. Here everybody has their own.
            if (local != null)
            {
                Vector4 here = local.transform.position;
                Shader.SetGlobalVector(FirstPlayer, here);
                Shader.SetGlobalVector(SecondPlayer, here);
                // The middle between both players, which is nowhere near either of them once they part. While building, it is the building.
                if (!GameManager.overridePlayerPosition) Shader.SetGlobalVector(PlayerPosition, here);
            }

            RemotePlayerInfo info = online ? session.GetPrimaryRemote() : null;
            // Both are on their way into a crusade together, only not equally fast.
            bool elsewhere = partner != null && info != null && info.HasState && info.Location != (int)PlayerFarming.Location &&
                PlayerFarming.Location != FollowerLocation.None && !HomeComing.IsRun(PlayerFarming.Location) &&
                // Not summoned yet, which hides the Goat by itself.
                _runtime.Arrival.Over;
            if (!elsewhere || _avatar != partner) Show();
            if (!elsewhere || !partner.gameObject.activeInHierarchy) return;
            _avatar = partner;
            foreach (Renderer part in partner.GetComponentsInChildren<Renderer>(false))
            {
                if (part.forceRenderingOff) continue;
                part.forceRenderingOff = true;
                _hidden.Add(part);
            }
            GameObject marker = partner.isLamb ? partner.CoopIndicatorLamb : partner.CoopIndicatorGoat;
            if (marker != null) marker.SetActive(false);
        }

        public void Show()
        {
            foreach (Renderer part in _hidden) if (part != null) part.forceRenderingOff = false;
            _hidden.Clear();
            _avatar = null;
        }
    }
}
