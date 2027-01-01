using System;
using System.Collections.Generic;
using System.Reflection;
using FMOD.Studio;
using GoatOverIP.Core.Net;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // What a ceremony does once and leaves to run: smoke, hearts, coins in the air, the edges of the screen, a shake, music and sounds that
    // go on until they are stopped. The machine that performs says so, and the one watching starts the same native effect.
    internal sealed class CeremonyEffects
    {
        private enum Cue : byte { Call, Loop, LoopEnd, Scene, Mood }

        internal enum Place : byte { Temple, Camp, Door }

        private static readonly List<MethodInfo> Methods = Build();
        private static readonly HashSet<string> Sounds = new HashSet<string>
        {
            "event:/atmos/hub_shore/water_lapping", "event:/building/building_bell_ring", "event:/building/finished_farmplot", "event:/cooking/fire_start", "event:/enemy/impact_squishy", "event:/fire/big_fire",
            "event:/followers/fight_loop", "event:/followers/love_hearts", "event:/material/body_cannibalised_loop", "event:/material/building_collapse", "event:/material/wood_barrel_impact",
            "event:/dialogue/followers/boss/fol_guardian_a", "event:/dialogue/followers/boss/fol_guardian_b", "event:/dialogue/followers/cannibal_eat_loop", "event:/dialogue/followers/cannibal_run", "event:/dialogue/followers/pitchfork_loop",
            "event:/dialogue/followers/possessed/sinners_pride_loop", "event:/dialogue/followers/scared_very_long", "event:/player/Curses/charm_curse", "event:/player/Curses/enemy_charmed", "event:/player/body_drop",
            "event:/player/body_wrap", "event:/player/gethit", "event:/player/harvest_meat", "event:/player/harvest_meat_done", "event:/player/layer_clothes", "event:/player/watering"
        };
        private static readonly string[] SoundFamilies = { "event:/ritual", "event:/sermon", "event:/Stings", "event:/hearts_of", "event:/dlc/ritual" };

        private readonly Action<Action<NetWriter>> _send;
        private readonly Func<bool> _performs, _watches;
        private readonly Dictionary<IntPtr, int> _loops = new Dictionary<IntPtr, int>();
        private readonly Dictionary<int, EventInstance> _copies = new Dictionary<int, EventInstance>();
        private int _lastLoop;

        // Some rituals leave the temple to show what they did to the cult, behind a black screen on the way there and back.
        // Where that is, how dark it is and what the sky does are told as they are at the moment, whichever ritual it is.
        private const float SceneInterval = 0.05f, SceneRepeat = 1f, LongestSilence = 4f;
        private CanvasGroup _curtain;
        private float _dark, _darkGoal, _heardAt, _nextScene, _toldAt, _toldDark;
        private Place _toldPlace;
        private int _toldSky;
        private bool _away;
        private static int _running;

        internal CeremonyEffects(Action<Action<NetWriter>> send, Func<bool> performs, Func<bool> watches)
        {
            _send = send;
            _performs = performs;
            _watches = watches;
        }

        /// <summary>For the trial.</summary>
        internal static List<string> Played { get; } = new List<string>();

        internal static IEnumerable<MethodBase> All => Methods;

        /// <summary>One of the effects that the partner repeats is being started.</summary>
        internal static bool IsRunning => _running > 0;
        internal static void Enter() => _running++;
        internal static void Leave() => _running--;

        // Both machines run the same game, so a place in this list names a method.
        private static List<MethodInfo> Build()
        {
            var found = new List<MethodInfo>();
            void Add(Type type, params string[] names)
            {
                foreach (string name in names)
                {
                    var same = new List<MethodInfo>();
                    foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                        if (method.Name == name && Array.TrueForAll(method.GetParameters(), parameter => Carries(parameter.ParameterType))) same.Add(method);
                    same.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                    found.AddRange(same);
                }
            }
            Add(typeof(BiomeConstants), "ChromaticAbberationTween", "VignetteTween", "DepthOfFieldTween", "ImpactFrameForDuration", "PsychedelicFadeIn", "PsychedelicFadeOut",
                "EmitConfettiVFX", "EmitHeartPickUpVFX", "EmitHitVFX", "EmitSmokeExplosionVFX", "EmitSmokeInteractionVFX", "EmitDisplacementEffect");
            Add(typeof(WarmthBarFake), "Play");
            Add(typeof(BuildingShrine), "ShowNudismDecos", "HideNudismDecos");
            Add(typeof(CameraManager), "ShakeCameraForDuration");
            Add(typeof(AudioManager), "SetMusicBaseID", "SetFollowersDance", "SetMusicPsychedelic");
            Add(typeof(ResourceCustomTarget), "Create");
            Add(typeof(SoulCustomTargetLerp), "Create");
            Add(typeof(SoulCustomTarget), "Create");
            return found;
        }

        private static bool Carries(Type type) => type == typeof(float) || type == typeof(int) || type == typeof(bool) || type == typeof(string) || type == typeof(Vector3) || type == typeof(Color) ||
            type.IsEnum || type == typeof(GameObject) || type == typeof(AnimationCurve) || typeof(Delegate).IsAssignableFrom(type);

        internal static bool Belongs(string sound)
        {
            if (sound == null || sound.Contains("menu") || sound.Contains("select")) return false;
            foreach (string family in SoundFamilies) if (sound.StartsWith(family, StringComparison.Ordinal)) return true;
            return Sounds.Contains(sound);
        }

        // ---------------- PERFORMING ----------------

        internal void OnCall(MethodBase method, object[] args)
        {
            if (!_performs()) return;
            int index = Methods.IndexOf((MethodInfo)method);
            if (index < 0) return;
            // Those that fly to a player are shown by the sermon.
            if (method.DeclaringType == typeof(SoulCustomTarget) && args[0] is GameObject goal && goal != null && goal.GetComponentInParent<PlayerFarming>() != null) return;
            _send(w =>
            {
                w.WriteByte((byte)Cue.Call);
                w.WriteByte((byte)index);
                ParameterInfo[] parameters = method.GetParameters();
                for (int i = 0; i < parameters.Length; i++) Write(w, parameters[i].ParameterType, args[i]);
            });
        }

        private static readonly AccessTools.FieldRef<MMTools.MMTransition> Transition = AccessTools.StaticFieldRefAccess<MMTools.MMTransition>(AccessTools.Field(typeof(MMTools.MMTransition), "mmTransition"));

        private static float Darkness()
        {
            MMTools.MMTransition transition = Transition();
            if (transition == null || !transition.gameObject.activeInHierarchy || transition.Images == null) return 0f;
            float most = 0f;
            foreach (MMTools.MMTransition.ImageAndAlpha part in transition.Images) if (part?.Image != null && part.Image.isActiveAndEnabled) most = Mathf.Max(most, part.Image.color.a);
            return most;
        }

        private static Place Here()
        {
            if (BiomeBaseManager.Instance == null || BiomeBaseManager.Instance.Church == null || BiomeBaseManager.Instance.Church.activeInHierarchy) return Place.Temple;
            return DoorRoomLocationManager.Instance != null && DoorRoomLocationManager.Instance.gameObject.activeInHierarchy ? Place.Door : Place.Camp;
        }

        private static int Sky()
        {
            Animator sky = DoorRoomLocationManager.Instance != null ? DoorRoomLocationManager.Instance.SkyAnimator : null;
            if (sky == null || !sky.isActiveAndEnabled) return 0;
            return (sky.IsInTransition(0) ? sky.GetNextAnimatorStateInfo(0) : sky.GetCurrentAnimatorStateInfo(0)).fullPathHash;
        }

        private void TellScene()
        {
            if (Time.unscaledTime < _nextScene) return;
            _nextScene = Time.unscaledTime + SceneInterval;
            float dark = Darkness();
            Place place = Here();
            int sky = place == Place.Door ? Sky() : 0;
            if (place == _toldPlace && sky == _toldSky && Mathf.Abs(dark - _toldDark) < 0.02f && Time.unscaledTime < _toldAt + SceneRepeat) return;
            _toldAt = Time.unscaledTime;
            _toldPlace = place;
            _toldSky = sky;
            _toldDark = dark;
            _send(w =>
            {
                w.WriteByte((byte)Cue.Scene);
                w.WriteByte((byte)place);
                w.WriteSingle(dark);
                w.WriteInt32(sky);
            });
        }

        /// <summary>The light over the whole cult while the ritual lasts.</summary>
        internal void OnMood(LocationManager where, bool blood)
        {
            if (_performs() && where == BaseLocationManager.Instance) _send(w =>
            {
                w.WriteByte((byte)Cue.Mood);
                w.WriteBool(blood);
            });
        }

        internal void OnLoop(string path, EventInstance loop)
        {
            if (!_performs() || !Belongs(path)) return;
            int id = ++_lastLoop;
            _loops[loop.handle] = id;
            _send(w =>
            {
                w.WriteByte((byte)Cue.Loop);
                w.WriteInt32(id);
                w.WriteString(path);
            });
        }

        internal void OnLoopEnd(EventInstance loop)
        {
            if (!_loops.TryGetValue(loop.handle, out int id)) return;
            _loops.Remove(loop.handle);
            _send(w =>
            {
                w.WriteByte((byte)Cue.LoopEnd);
                w.WriteInt32(id);
            });
        }

        private static void Write(NetWriter w, Type type, object value)
        {
            if (type == typeof(float)) w.WriteSingle((float)value);
            else if (type == typeof(int)) w.WriteInt32((int)value);
            else if (type == typeof(bool)) w.WriteBool((bool)value);
            else if (type == typeof(string)) w.WriteString((string)value ?? string.Empty);
            else if (type.IsEnum) w.WriteInt32(Convert.ToInt32(value));
            else if (type == typeof(Vector3)) EncounterValues.Write(w, (Vector3)value);
            else if (type == typeof(Color))
            {
                var color = (Color)value;
                w.WriteSingle(color.r);
                w.WriteSingle(color.g);
                w.WriteSingle(color.b);
                w.WriteSingle(color.a);
            }
            // Where something flies to. Who that is does not matter to somebody watching.
            else if (type == typeof(GameObject)) EncounterValues.Write(w, value is GameObject target && target != null ? target.transform.position : Vector3.zero);
        }

        // ---------------- WATCHING ----------------

        internal void Receive(NetReader r)
        {
            switch ((Cue)r.ReadByte())
            {
                case Cue.Call:
                    int index = r.ReadByte();
                    if (index < Methods.Count) Play(Methods[index], r);
                    break;
                case Cue.Scene:
                    var place = (Place)r.ReadByte();
                    float dark = r.ReadSingle();
                    int sky = r.ReadInt32();
                    if (!_watches()) break;
                    _heardAt = Time.unscaledTime;
                    _darkGoal = dark;
                    if (place != _shown) Go(place);
                    if (sky != 0 && place == Place.Door && sky != Sky() && DoorRoomLocationManager.Instance?.SkyAnimator != null) DoorRoomLocationManager.Instance.SkyAnimator.CrossFadeInFixedTime(sky, 0.5f, 0);
                    break;
                case Cue.Mood:
                    bool blood = r.ReadBool();
                    if (!_watches() || BaseLocationManager.Instance == null) break;
                    if (blood) BaseLocationManager.Instance.EnableBloodMoon();
                    else BaseLocationManager.Instance.EnableNudism();
                    break;
                case Cue.Loop:
                {
                    int id = r.ReadInt32();
                    string path = r.ReadString();
                    if (!_watches() || !Belongs(path)) break;
                    _copies[id] = AudioManager.Instance.CreateLoop(path, playLoop: true);
                    Played.Add(path);
                    break;
                }
                case Cue.LoopEnd:
                {
                    int id = r.ReadInt32();
                    if (!_copies.TryGetValue(id, out EventInstance loop)) break;
                    _copies.Remove(id);
                    AudioManager.Instance.StopLoop(loop);
                    break;
                }
            }
        }

        private void Play(MethodInfo method, NetReader r)
        {
            ParameterInfo[] parameters = method.GetParameters();
            var args = new object[parameters.Length];
            GameObject goal = null;
            for (int i = 0; i < args.Length; i++)
            {
                Type type = parameters[i].ParameterType;
                if (type == typeof(float)) args[i] = r.ReadSingle();
                else if (type == typeof(int)) args[i] = r.ReadInt32();
                else if (type == typeof(bool)) args[i] = r.ReadBool();
                else if (type == typeof(string)) args[i] = r.ReadString();
                else if (type.IsEnum) args[i] = Enum.ToObject(type, r.ReadInt32());
                else if (type == typeof(Vector3)) args[i] = EncounterValues.ReadVector3(r);
                else if (type == typeof(Color)) args[i] = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                else if (type == typeof(GameObject))
                {
                    goal = new GameObject("Ceremony goal");
                    goal.transform.position = EncounterValues.ReadVector3(r);
                    UnityEngine.Object.Destroy(goal, 10f);
                    args[i] = goal;
                }
                // What happens when it arrives has happened on the other machine.
                else if (type == typeof(Action)) args[i] = (Action)(() => { });
            }
            object target = method.IsStatic ? null : method.DeclaringType == typeof(BiomeConstants) ? BiomeConstants.Instance :
                method.DeclaringType == typeof(CameraManager) ? CameraManager.instance :
                method.DeclaringType == typeof(BuildingShrine) ? (BuildingShrine.Shrines.Count > 0 ? BuildingShrine.Shrines[0] : null) : (object)AudioManager.Instance;
            if (!_watches() || !method.IsStatic && target as UnityEngine.Object == null) return;
            Played.Add(method.Name);
            method.Invoke(target, args);
        }

        // The two of them stay in the temple as far as the game is concerned, on both machines.
        private Place _shown;
        private void Go(Place place)
        {
            BiomeBaseManager cult = BiomeBaseManager.Instance;
            _shown = place;
            if (cult == null || !_away && place == Place.Temple) return;
            SetActivatable(false);
            switch (place)
            {
                case Place.Camp: cult.ActivateRoom(false); break;
                case Place.Door: cult.ActivateDoorRoom(); break;
                default: cult.ActivateChurch(); break;
            }
            _away = place != Place.Temple;
            // They go along, as the ritual itself takes them.
            ChurchFollowerManager church = ChurchFollowerManager.Instance;
            if (church != null && church.Sparkles != null && BiomeConstants.Instance != null)
                church.Sparkles.transform.SetParent(_away ? BiomeConstants.Instance.transform : church.transform);
            _dark = 1f;
            Played.Add("to " + place);
            if (!_away) cult.StartCoroutine(Settle());
        }

        private System.Collections.IEnumerator Settle()
        {
            yield return null;
            yield return null;
            if (!_away) SetActivatable(true);
        }

        private static void SetActivatable(bool now)
        {
            foreach (LocationManager place in new LocationManager[] { BaseLocationManager.Instance, ChurchLocationManager.Instance, DoorRoomLocationManager.Instance })
                if (place != null) place.Activatable = now;
        }

        internal bool IsAway => _away;

        internal void Tick()
        {
            if (_performs()) TellScene();
            if (Time.unscaledTime > _heardAt + LongestSilence) _darkGoal = 0f;
            if (_dark == 0f && _darkGoal == 0f) return;
            _dark = Mathf.MoveTowards(_dark, _darkGoal, 6f * Mathf.Min(Time.unscaledDeltaTime, 0.1f));
            if (_curtain == null) _curtain = MakeCurtain();
            _curtain.alpha = _dark;
            _curtain.gameObject.SetActive(_dark > 0f);
        }

        private static CanvasGroup MakeCurtain()
        {
            var root = new GameObject("Ceremony curtain", typeof(Canvas), typeof(CanvasGroup));
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            var black = new GameObject("Black", typeof(UnityEngine.UI.Image));
            black.transform.SetParent(root.transform, worldPositionStays: false);
            var image = black.GetComponent<UnityEngine.UI.Image>();
            image.color = Color.black;
            image.raycastTarget = false;
            image.rectTransform.anchorMin = Vector2.zero;
            image.rectTransform.anchorMax = Vector2.one;
            image.rectTransform.offsetMin = image.rectTransform.offsetMax = Vector2.zero;
            return root.GetComponent<CanvasGroup>();
        }

        internal void Stop()
        {
            // Nobody is left to bring this player back.
            if (_away && PlayerFarming.Location == FollowerLocation.Church) Go(Place.Temple);
            _away = false;
            _shown = Place.Temple;
            _darkGoal = 0f;

            foreach (EventInstance loop in _copies.Values) AudioManager.Instance?.StopLoop(loop);
            _copies.Clear();
            _loops.Clear();
        }
    }
}
