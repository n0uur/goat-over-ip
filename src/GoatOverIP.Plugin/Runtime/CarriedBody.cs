using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The game takes a body off the ground only for whoever carries it. For the other player it would lie there all the while.
    internal static class CarriedBody
    {
        private static int _follower = -1;
        private static DeadWorshipper _body;

        internal static void Tick(PlayerFarming partner)
        {
            bool here = partner != null && partner.gameObject.activeInHierarchy;
            int carried = here ? partner.CarryingDeadFollowerID : -1;
            if (carried != _follower || carried == -1)
            {
                if (_body != null) _body.ShowBody();
                _body = null;
                _follower = carried;
                // Its walk may still be the one for a blizzard, which the game changes only where somebody carries.
                if (carried != -1) partner.playerController.ResetSpecialMovingAnimations();
            }
            if (carried == -1) return;
            if (_body == null) _body = DeadWorshipper.DeadWorshippers.Find(one => one != null && one.StructureInfo != null && one.StructureInfo.FollowerID == carried);
            if (_body != null && (_body.Spine.gameObject.activeSelf || _body.ItemIndicator.activeSelf)) _body.HideBody();
        }
    }
}
