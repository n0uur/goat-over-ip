using System.Collections;
using GoatOverIP.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Whenever the cult is loaded, native lets every player it knows rise from the circle, and brings the second one back with the
    // whole summoning. That is right after a crusade, from which both return. From anywhere else one comes home alone, and the
    // partner may be in the cult all along or somewhere else entirely.
    internal static class HomeComing
    {
        private const float Longest = 4f, Patience = 3f, LongestBurst = 2.5f;
        private static readonly System.Reflection.MethodInfo NativeRoutine = AccessTools.Method(typeof(Interaction_BaseTeleporter), "DoTeleportRoutine");

        private static bool _onRun, _together;

        /// <summary>How often the partner's avatar was kept out of an arrival, for the trial.</summary>
        internal static int KeptOut { get; private set; }

        private static bool Online(out MultiplayerRuntime runtime)
        {
            runtime = Plugin.Runtime;
            return runtime?.Session != null && runtime.Session.IsActive && runtime.Session.Phase == ConnectionPhase.InGame &&
                (runtime.Session.IsClient || runtime.Session.HasRemotePlayers);
        }

        internal static bool IsRun(FollowerLocation place) => LocationManager.LocationIsDungeon(place) || GameManager.IsDungeon(place);

        // Every frame. Remembers whether the last place away from home was a crusade with both in it.
        public static void Track(SessionState session)
        {
            FollowerLocation here = PlayerFarming.Location;
            if (here == FollowerLocation.None || here == FollowerLocation.Base || here == FollowerLocation.Church) return;
            if (!IsRun(here))
            {
                _onRun = false;
                return;
            }
            // Whoever is faster is home first, so once is enough.
            if (session.GetPrimaryRemote() is RemotePlayerInfo partner && partner.HasState && IsRun((FollowerLocation)partner.Location)) _onRun = true;
        }

        /// <summary>False when the routine starts a little later, with the Goat already there.</summary>
        public static bool BeforeTeleportIn(Interaction_BaseTeleporter circle)
        {
            if (!Online(out MultiplayerRuntime runtime)) return true;
            _together = _onRun;
            _onRun = false;
            // The avatars are looked after by RemotePlayerController.
            PlayerFarming.AutoRespawn = false;
            Plugin.Log?.Info($"[HOME] Back in the cult, {(_together ? "together" : "alone")}.");
            bool needsGoat = _together || !runtime.Session.LocalIsLamb;
            if (!needsGoat || PlayerFarming.players.Count > 1) return true;
            circle.StartCoroutine(ArriveWithGoat(circle, runtime));
            return false;
        }

        private static IEnumerator ArriveWithGoat(Interaction_BaseTeleporter circle, MultiplayerRuntime runtime)
        {
            for (float end = Time.unscaledTime + Patience; Time.unscaledTime < end && !(PlayerFarming.players.Count > 0 && PlayerFarming.players[0] != null &&
                PlayerFarming.players[0].state != null && PlayerFarming.players[0].Spine?.AnimationState != null);) yield return null;
            if (PlayerFarming.players.Count == 1) runtime.RemotePlayers.SpawnGoat();
            yield return circle.StartCoroutine((IEnumerator)NativeRoutine.Invoke(circle, null));
        }

        /// <summary>False with something else to wait for when this player did not travel.</summary>
        public static bool BeforeArrival(PlayerFarming player, ref IEnumerator routine)
        {
            if (_together || !Online(out MultiplayerRuntime runtime) || player.isLamb == runtime.Session.LocalIsLamb) return true;
            KeptOut++;
            // Native waits for the first player's arrival before it gives the controls back.
            routine = Wait(PlayerFarming.players.Count > 0 && PlayerFarming.players[0] == player ? Longest : 0f);
            return false;
        }

        // For a moment of the burst native paints everybody black who is in any animation, and turns that back at the end of one of
        // them. The partner's comes over the network and may be cut off, or belong to something else.
        public static void AfterBurst(Interaction_BaseTeleporter circle)
        {
            if (!Online(out MultiplayerRuntime runtime)) return;
            foreach (PlayerFarming player in PlayerFarming.players)
                if (player != null && !_together && player.isLamb != runtime.Session.LocalIsLamb) Unpaint(circle, player);
            circle.StartCoroutine(UnpaintLater(circle));
        }

        private static IEnumerator UnpaintLater(Interaction_BaseTeleporter circle)
        {
            yield return new WaitForSeconds(LongestBurst);
            foreach (PlayerFarming player in PlayerFarming.players) if (player != null) Unpaint(circle, player);
        }

        private static void Unpaint(Interaction_BaseTeleporter circle, PlayerFarming player)
        {
            if (player.Spine == null || circle.originalMaterial == null ||
                !player.Spine.CustomMaterialOverride.TryGetValue(circle.originalMaterial, out Material paint) ||
                circle.PlayerStencilRT == null || System.Array.IndexOf(circle.PlayerStencilRT, paint) < 0) return;
            player.Spine.CustomMaterialOverride.Remove(circle.originalMaterial);
        }

        // ---------------- WATCHING THE PARTNER COME HOME ----------------

        private const float Gathering = 2f;
        private static readonly int WarpIn = Animator.StringToHash("warpIn"), WarpOut = Animator.StringToHash("warpOut");
        private static PlayerFarming _gathering, _leaving;
        private static float _gatheringSince;

        // Here the partner's arrival is only an animation from the network. What the circle adds to it belongs to the native routine
        // of whoever travels: the burst, and the black figure in it.
        public static void WatchPartner()
        {
            if (!Online(out MultiplayerRuntime runtime) || PlayerFarming.Location != FollowerLocation.Base) return;
            PlayerFarming local = runtime.RemotePlayers.LocalPlayer, partner = runtime.RemotePlayers.RemotePlayer;
            Interaction_BaseTeleporter circle = Interaction_BaseTeleporter.Instance;
            if (local == null || partner == null || circle == null || partner.Spine?.AnimationState == null || !partner.gameObject.activeInHierarchy) return;
            // After a crusade both rise at nearly the same time, each in their own routine. The circle is the same one.
            bool busy = local.state.CURRENT_STATE == StateMachine.State.CustomAnimation && Vector2.Distance(local.transform.position, circle.transform.position) < 1f;
            if (_together && busy) return;

            Spine.TrackEntry track = partner.Spine.AnimationState.GetCurrent(0);
            bool rising = track?.Animation?.Name == "warp-in-up", leaving = track?.Animation?.Name == "warp-out-down";
            Leave(circle, partner, leaving, rising, busy);
            // Somebody who summons the Goat on the circle has been standing there.
            Gather(circle, partner, rising || leaving || runtime.Arrival.Plays || track?.Animation?.Name == "spawn-goat", busy);
            if ((rising || leaving) && Burst(track.Animation, out float begins, out float ends) && track.TrackTime >= begins && track.TrackTime < ends) Paint(circle, partner);
            else Unpaint(circle, partner);
        }

        // The circle opens under somebody who goes elsewhere, and once more should they think better of it.
        private static void Leave(Interaction_BaseTeleporter circle, PlayerFarming partner, bool leaving, bool rising, bool busy)
        {
            if (leaving && _leaving != partner)
            {
                _leaving = partner;
                if (!busy) Turn(circle, WarpOut);
            }
            if (leaving || _leaving == null) return;
            _leaving = null;
            if (rising && !busy) Turn(circle, WarpIn);
        }

        private static void Turn(Interaction_BaseTeleporter circle, int way)
        {
            circle.animator.SetTrigger(way);
            AudioManager.Instance.PlayOneShot("event:/pentagram/pentagram_teleport_segment", circle.gameObject);
        }

        // For a second the circle gathers and nobody stands in it.
        private static void Gather(Interaction_BaseTeleporter circle, PlayerFarming partner, bool seen, bool busy)
        {
            bool waits = !seen && partner.state.CURRENT_STATE == StateMachine.State.CustomAnimation &&
                Vector2.Distance(partner.transform.position, circle.transform.position) < 1f;
            if (waits && _gathering != partner)
            {
                _gathering = partner;
                _gatheringSince = Time.unscaledTime;
                if (!busy) Turn(circle, WarpIn);
            }
            if (_gathering == null) return;
            bool hidden = waits && Time.unscaledTime - _gatheringSince < Gathering;
            if (_gathering.Spine.TryGetComponent(out MeshRenderer body)) body.enabled = !hidden;
            if (!waits) _gathering = null;
        }

        private static bool Burst(Spine.Animation rise, out float begins, out float ends)
        {
            begins = ends = -1f;
            foreach (Spine.Timeline timeline in rise.Timelines)
            {
                if (!(timeline is Spine.EventTimeline marks)) continue;
                foreach (Spine.Event mark in marks.Events)
                    if (mark.Data.Name == "warp-in-burst_start") begins = mark.Time;
                    else if (mark.Data.Name == "warp-in-burst_end") ends = mark.Time;
            }
            // Whoever sinks into it stays black.
            if (ends <= begins) ends = rise.Duration;
            return begins >= 0f && ends > begins;
        }

        private static void Paint(Interaction_BaseTeleporter circle, PlayerFarming player)
        {
            int index = PlayerFarming.players.IndexOf(player);
            if (circle.originalMaterial == null || circle.PlayerStencilRT == null || index < 0 || index >= circle.PlayerStencilRT.Length ||
                player.Spine.CustomMaterialOverride.ContainsKey(circle.originalMaterial)) return;
            player.Spine.CustomMaterialOverride.Add(circle.originalMaterial, circle.PlayerStencilRT[index]);
        }

        private static IEnumerator Wait(float seconds)
        {
            if (seconds > 0f) yield return new WaitForSeconds(seconds);
        }
    }
}
