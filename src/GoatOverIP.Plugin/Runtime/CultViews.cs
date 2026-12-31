using System;
using System.Collections.Generic;
using HarmonyLib;

namespace GoatOverIP.Plugin.Runtime
{
    // Tells the interface about cult data the partner changed, through the game's own events.
    internal static class CultViews
    {
        private static readonly AccessTools.FieldRef<Action<bool, NotificationData>> FaithUpdated =
            AccessTools.StaticFieldRefAccess<Action<bool, NotificationData>>(AccessTools.Field(typeof(CultFaithManager), "OnUpdateFaith"));

        private static int _abilityPoints = -1;
        private static readonly HashSet<UpgradeSystem.Type> Upgrades = new HashSet<UpgradeSystem.Type>();
        private static readonly HashSet<DoctrineUpgradeSystem.DoctrineType> Doctrines = new HashSet<DoctrineUpgradeSystem.DoctrineType>();

        internal static void Remember(DataManager cult)
        {
            Upgrades.Clear();
            Upgrades.UnionWith(cult.UnlockedUpgrades);
            Doctrines.Clear();
            Doctrines.UnionWith(cult.DoctrineUnlockedUpgrades);
            _abilityPoints = cult.AbilityPoints;
        }

        internal static void Refresh(HashSet<string> fields, Dictionary<ObjectivesData, string> objectives, Action<Action> guard)
        {
            DataManager cult = DataManager.Instance;
            if (fields.Contains("Thoughts") || fields.Contains("CultFaith") || fields.Contains("StaticFaith"))
                guard(() => FaithUpdated()?.Invoke(true, null));
            if (fields.Contains("UnlockedUpgrades"))
                foreach (UpgradeSystem.Type type in cult.UnlockedUpgrades.ToArray())
                    if (Upgrades.Add(type)) guard(() => UpgradeSystem.OnAbilityUnlocked?.Invoke(type));
            if (fields.Contains("DoctrineUnlockedUpgrades"))
                foreach (DoctrineUpgradeSystem.DoctrineType type in cult.DoctrineUnlockedUpgrades.ToArray())
                    if (Doctrines.Add(type)) guard(() => DoctrineUpgradeSystem.OnDoctrineUnlocked?.Invoke(type));
            if (fields.Contains("AbilityPoints") && cult.AbilityPoints != _abilityPoints)
            {
                _abilityPoints = cult.AbilityPoints;
                guard(() => UpgradeSystem.OnAbilityPointDelta?.Invoke());
            }
            if (fields.Contains("TempleLevel") || fields.Contains("TempleBorder")) guard(UnlockViews.DecorateTemple);
            if (fields.Contains("ShowCultFaith") && cult.ShowCultFaith && CultFaithManager.Instance != null) guard(CultFaithManager.Instance.Reveal);
            if (fields.Contains("ShowCultHunger") && cult.ShowCultHunger && HungerBar.Instance != null) guard(HungerBar.Instance.Reveal);
            if (fields.Contains("ShowCultIllness") && cult.ShowCultIllness && IllnessBar.Instance != null) guard(IllnessBar.Instance.Reveal);
            if (fields.Contains("ShowCultWarmth") && cult.ShowCultWarmth && WarmthBar.Instance != null) guard(WarmthBar.Instance.Reveal);
            if (fields.Contains("CurrentWeatherEvent")) guard(ClientClock.WeatherEventChanged);

            foreach (KeyValuePair<ObjectivesData, string> pair in new List<KeyValuePair<ObjectivesData, string>>(objectives))
                guard(() => ShowObjective(pair.Key, pair.Value));
        }

        // ObjectiveManager's own listeners start follow-up quests. Those arrive as data.
        private static void ShowObjective(ObjectivesData objective, string list)
        {
            if (!objective.IsInitialised()) AccessTools.Field(typeof(ObjectivesData), "initialised").SetValue(objective, true);
            string name = list == "Objectives" ? "OnObjectiveAdded" : list == "CompletedObjectives" ? "OnObjectiveCompleted" :
                list == "FailedObjectives" ? "OnObjectiveFailed" : "OnObjectiveUpdated";
            ObjectiveManager.InvokeOrQueue(() =>
            {
                var listeners = (MulticastDelegate)AccessTools.Field(typeof(ObjectiveManager), name).GetValue(null);
                if (listeners == null) return;
                foreach (Delegate listener in listeners.GetInvocationList())
                    if (!(listener.Target is ObjectiveManager)) ((ObjectiveManager.ObjectiveUpdated)listener)(objective);
            });
            if (list == "Objectives" && (objective.AutoTrack || !ObjectiveManager.AnyTracked())) ObjectiveManager.TrackGroup(objective.UniqueGroupID);
        }
    }
}
