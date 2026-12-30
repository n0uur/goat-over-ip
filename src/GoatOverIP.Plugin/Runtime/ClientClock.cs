using System;
using System.Collections.Generic;
using GoatOverIP.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The client's day runs for the eye only: light, sound and clocks follow, the cult does not live on by itself.
    internal static class ClientClock
    {
        private static readonly Action<float> SetDelta = Setter<float>("DeltaGameTime");
        private static readonly Action<int> SetHour = Setter<int>("CurrentHour");
        private static readonly Action<int> SetMinute = Setter<int>("CurrentMinute");
        private static readonly Action MoveGrass =
            AccessTools.MethodDelegate<Action>(AccessTools.Method(typeof(TimeManager), "UpdateGrassRegions"));

        private static readonly HashSet<Type> Simulation = new HashSet<Type>
        {
            typeof(FollowerBrain), typeof(SeasonsManager), typeof(WeatherSystemController), typeof(GameManager), typeof(ObjectiveManager),
            typeof(WeedManager), typeof(IllnessBar), typeof(Interaction_Ranch), typeof(Interaction_Ranchable), typeof(Interaction_Hatchery),
            typeof(DeadWorshipper), typeof(BiomeBaseManager), typeof(RemoveOnNewDay), typeof(PlayerFarming), typeof(Interaction_Trader),
            typeof(Interaction_DevotionShop)
        };

        private static SeasonsManager.WeatherEvent _weatherEvent;

        internal static bool Active
        {
            get
            {
                SessionState session = Plugin.Runtime?.Session;
                return session != null && session.IsClient && session.Phase == ConnectionPhase.InGame;
            }
        }

        private static Action<V> Setter<V>(string property) =>
            AccessTools.MethodDelegate<Action<V>>(AccessTools.PropertySetter(typeof(TimeManager), property));

        internal static void Advance(float gameMinutes)
        {
            if (gameMinutes <= 0f) return;
            SetDelta(gameMinutes);
            if (!TimeManager.PauseGameTime) TimeManager.CurrentGameTime += gameMinutes;
            SetHour(Mathf.FloorToInt(TimeManager.CurrentGameTime / 60f));
            SetMinute(Mathf.FloorToInt(TimeManager.CurrentGameTime % 60f));
            MoveGrass();
        }

        internal static void SetDay(int day, int phase)
        {
            DataManager cult = DataManager.Instance;
            bool newDay = cult.CurrentDayIndex != day, newPhase = cult.CurrentPhaseIndex != phase;
            if (!newDay && !newPhase) return;
            cult.CurrentDayIndex = day;
            cult.CurrentPhaseIndex = phase;
            using (Plugin.Runtime.CultState.Quiet())
            {
                AudioManager.Instance?.ToggleFilter(SoundParams.Night, toggle: TimeManager.CurrentPhase == DayPhase.Night);
                if (newPhase) Tell(TimeManager.OnNewPhaseStarted);
                if (newDay) Tell(TimeManager.OnNewDayStarted);
            }
        }

        internal static void SetSeason(SeasonsManager.Season season)
        {
            if (SeasonsManager.CurrentSeason == season) return;
            SeasonsManager.PreviousSeason = SeasonsManager.CurrentSeason;
            SeasonsManager.CurrentSeason = season;
            using (Plugin.Runtime.CultState.Quiet()) Tell(Event("OnSeasonChanged"), season);
        }

        internal static void WeatherEventChanged()
        {
            if (!Active) return;
            SeasonsManager.WeatherEvent before = _weatherEvent, now = DataManager.Instance.CurrentWeatherEvent;
            _weatherEvent = now;
            if (before == now) return;
            if (before == SeasonsManager.WeatherEvent.Blizzard) Tell(Event("OnBlizzardEnded"), before);
            if (before != SeasonsManager.WeatherEvent.None) Tell(Event("OnWeatherEnded"), before);
            if (now == SeasonsManager.WeatherEvent.None) return;
            HUD_DisplayName.Play($"NAMES/Season/{now}", 3, HUD_DisplayName.Positions.Centre);
            Tell(Event("OnWeatherBegan"), now);
            if (now == SeasonsManager.WeatherEvent.Blizzard) Tell(Event("OnBlizzardBegan"), now);
        }

        internal static void Remember(DataManager cult) => _weatherEvent = cult.CurrentWeatherEvent;

        private static Delegate Event(string name) => (Delegate)AccessTools.Field(typeof(SeasonsManager), name).GetValue(null);

        private static void Tell(Delegate listeners, params object[] arguments)
        {
            if (listeners == null) return;
            foreach (Delegate listener in listeners.GetInvocationList())
            {
                if (IsSimulation(listener)) continue;
                try { listener.DynamicInvoke(arguments); }
                catch (Exception ex) { Plugin.Log.Warn($"[CLOCK] {listener.Method.DeclaringType?.Name}: {ex.InnerException?.Message ?? ex.Message}"); }
            }
        }

        private static bool IsSimulation(Delegate listener)
        {
            Type type = listener.Target?.GetType() ?? listener.Method.DeclaringType;
            while (type != null && type.IsNested && type.Name.StartsWith("<", StringComparison.Ordinal)) type = type.DeclaringType;
            if (type == null) return false;
            return Simulation.Contains(type) || typeof(StructureBrain).IsAssignableFrom(type) || typeof(FollowerTask).IsAssignableFrom(type);
        }
    }
}
