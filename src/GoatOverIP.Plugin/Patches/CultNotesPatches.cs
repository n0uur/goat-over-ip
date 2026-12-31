using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Kind = GoatOverIP.Plugin.Runtime.CultNotes.Kind;
using Note = GoatOverIP.Plugin.Runtime.CultNotes.Note;

namespace GoatOverIP.Plugin.Patches
{
    // The large words across the screen. New recruits have their own way of being announced, and a worn weapon or curse is one player's.
    [HarmonyPatch(typeof(NotificationCentreScreen), nameof(NotificationCentreScreen.Play), typeof(NotificationCentre.NotificationType))]
    internal static class ScreenNotesPatch
    {
        private static bool Prefix(NotificationCentre.NotificationType Notification)
        {
            switch (Notification)
            {
                case NotificationCentre.NotificationType.NewRecruit:
                case NotificationCentre.NotificationType.WeaponDamaged:
                case NotificationCentre.NotificationType.WeaponDestroyed:
                case NotificationCentre.NotificationType.CurseDamaged:
                case NotificationCentre.NotificationType.CurseDestroyed:
                    return true;
                default:
                    return Plugin.Runtime?.Notes?.OnNote(new Note { Kind = Kind.Screen, Type = (int)Notification, First = -1, Second = -1 }) ?? true;
            }
        }
    }

    [HarmonyPatch(typeof(NotificationCentre))]
    internal static class CultNotesPatches
    {
        private static bool Say(in Note note) => Plugin.Runtime?.Notes?.OnNote(note) ?? true;

        [HarmonyPrefix, HarmonyPatch(nameof(NotificationCentre.PlayFaithNotification))]
        private static bool Faith(string locKey, float faithDelta, NotificationBase.Flair flair, int followerID, string[] args) =>
            Say(new Note { Kind = Kind.Faith, Term = locKey, Delta = faithDelta, Flair = (int)flair, First = followerID, Second = -1, Args = args });

        [HarmonyPrefix, HarmonyPatch(nameof(NotificationCentre.PlayFollowerNotification))]
        private static bool Follower(NotificationCentre.NotificationType type, FollowerBrainInfo info, NotificationFollower.Animation followerAnimation) =>
            info == null || Say(new Note { Kind = Kind.Follower, Type = (int)type, First = info.ID, Second = -1, FirstLook = (int)followerAnimation });

        [HarmonyPrefix, HarmonyPatch(nameof(NotificationCentre.PlayRelationshipNotification))]
        private static bool Relationship(NotificationCentre.NotificationType type, FollowerInfo followerInfo, NotificationFollower.Animation followerAnimation,
            FollowerInfo otherFollowerInfo, NotificationFollower.Animation otherAnimation) => followerInfo == null || otherFollowerInfo == null ||
            Say(new Note { Kind = Kind.Relationship, Type = (int)type, First = followerInfo.ID, Second = otherFollowerInfo.ID, FirstLook = (int)followerAnimation, SecondLook = (int)otherAnimation });

        [HarmonyPrefix, HarmonyPatch(nameof(NotificationCentre.PlayGenericNotificationNonLocalizedParams))]
        private static bool Words(string locKey, string[] nonLocalizedParameters) => Say(new Note { Kind = Kind.Words, Term = locKey, First = -1, Second = -1, Args = nonLocalizedParameters });

        [HarmonyPrefix, HarmonyPatch(nameof(NotificationCentre.PlayGenericNotificationLocalizedParams))]
        private static bool Terms(string locKey, string[] localizedParameters) => Say(new Note { Kind = Kind.Terms, Term = locKey, First = -1, Second = -1, Args = localizedParameters });
    }
}
