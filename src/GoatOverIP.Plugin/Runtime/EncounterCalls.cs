using System;
using CotL.Projectiles;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The native methods through which enemy brains start weapons, effects and sounds. Both machines run the same
    // game assembly, so a position in this sorted list names a method.
    internal static class EncounterCalls
    {
        private static readonly Type[] Weapons =
        {
            typeof(Projectile), typeof(ProjectileCircleBase), typeof(ProjectileLine), typeof(ProjectileCross),
            typeof(ProjectileVerticalSlash), typeof(GrenadeBullet), typeof(MortarBomb), typeof(KnockableMortarBomb),
            typeof(EnemyBomb), typeof(Bomb), typeof(IcicleControl), typeof(TrapRockFall), typeof(TrapSpikes), typeof(TrapSpike),
            typeof(TrapPoison), typeof(TrapLava), typeof(TrapGoop), typeof(TrapFleshBall), typeof(TrapRopeChainHook),
            typeof(LightningStrikeAttack), typeof(LightningRingExplosion), typeof(Explosion), typeof(ArrowBeam),
            typeof(ArrowLightningBeam), typeof(ArrowLightning), typeof(ChainHook), typeof(ThrownAxe_Enemy),
            typeof(ExecutionerAxe), typeof(EnemyOoglerBell), typeof(BruteRock), typeof(Tentacle), typeof(TennisBall),
            typeof(SimpleVFX), typeof(SimpleParticleVFX), typeof(VFXParticle)
        };

        // Native callbacks, and Projectile's volleys: those are described bullet by bullet, with everything the caller changed on them.
        private static readonly HashSet<string> Excluded = new HashSet<string>
        {
            "Awake", "Start", "OnEnable", "OnDisable", "OnDestroy", "Update", "FixedUpdate", "LateUpdate", "OnRecycled",
            "OnHit", "OnDie", "OnHookHit", "OnDrawGizmos", "OnDrawGizmosSelected", "Deflect", "UseLowQualityAnimation",
            "CreateExplosionPool", "CreateProjectiles", "CreatePlayerProjectiles", "EmitBurnVFX", "DebugEnable", "DebugDisable"
        };

        private static readonly List<MethodInfo> Methods = Build();
        private static readonly Dictionary<MethodBase, ushort> Indices = Index();
        private static readonly Dictionary<MethodBase, ParameterInfo[]> Parameters = new Dictionary<MethodBase, ParameterInfo[]>();

        public static IEnumerable<MethodBase> All(bool creators)
        {
            foreach (MethodInfo method in Methods)
                if (CreatesObject(method) == creators) yield return method;
        }

        public static bool TryIndex(MethodBase method, out ushort index) => Indices.TryGetValue(method, out index);
        public static MethodInfo At(int index) => index < Methods.Count ? Methods[index] : null;

        public static bool CreatesObject(MethodBase method) =>
            method is MethodInfo info && typeof(UnityEngine.Object).IsAssignableFrom(info.ReturnType);

        public static ParameterInfo[] ParametersOf(MethodBase method)
        {
            if (!Parameters.TryGetValue(method, out ParameterInfo[] parameters))
            {
                parameters = method.GetParameters();
                Parameters.Add(method, parameters);
            }
            return parameters;
        }

        // The telegraph colour is set again every frame.
        public static bool IsContinuousFlash(int index) => Methods[index].Name == nameof(SimpleSpineFlash.FlashWhite) ||
            Methods[index].Name == nameof(SimpleSpineFlash.FlashRed);

        public static bool IsSingleton(Type type) => type == typeof(BiomeConstants) || type == typeof(AudioManager) ||
            type == typeof(GameManager) || type == typeof(CameraManager) || type == typeof(UIBossHUD);

        public static UnityEngine.Object SingletonOf(Type type)
        {
            if (type == typeof(BiomeConstants)) return BiomeConstants.Instance;
            if (type == typeof(AudioManager)) return AudioManager.Instance;
            if (type == typeof(GameManager)) return GameManager.GetInstance();
            if (type == typeof(CameraManager)) return CameraManager.instance;
            return UIBossHUD.Instance;
        }

        private static List<MethodInfo> Build()
        {
            var found = new HashSet<MethodInfo>();
            Type[] all = AccessTools.GetTypesFromAssembly(typeof(Projectile).Assembly);
            foreach (Type type in all)
                if (Array.Exists(Weapons, weapon => weapon.IsAssignableFrom(type) || (type.IsAssignableFrom(weapon) && IsEffectBase(type))))
                    Add(found, type, method => !method.IsStatic || method.Name.StartsWith("Create") || method.Name.StartsWith("Clear") ||
                        method.Name.StartsWith("RemoveAll") || method.Name.StartsWith("Spawn"));

            Add(found, typeof(SimpleSpineFlash), method => method.Name == nameof(SimpleSpineFlash.FlashWhite) ||
                method.Name == nameof(SimpleSpineFlash.FlashRed) || method.Name.StartsWith("FlashFill") || method.Name == nameof(SimpleSpineFlash.Flash) ||
                method.Name == nameof(SimpleSpineFlash.Tint) || method.Name == nameof(SimpleSpineFlash.ResetColour));
            Add(found, typeof(BiomeConstants), method => method.Name.StartsWith("Emit") ||
                method.Name == nameof(BiomeConstants.ImpactFrameForDuration) || method.Name == nameof(BiomeConstants.SpawnPuffEffect));
            Add(found, typeof(CameraManager), method => method.Name == nameof(CameraManager.shakeCamera) ||
                method.Name == nameof(CameraManager.ShakeCameraForDuration));
            Add(found, typeof(AudioManager), method => method.Name.StartsWith("PlayOneShot") || method.Name == nameof(AudioManager.PlayMusic) ||
                method.Name == nameof(AudioManager.SetMusicRoomID) || method.Name == nameof(AudioManager.SetMusicCombatState) ||
                method.Name == nameof(AudioManager.SetMusicParam));
            Add(found, typeof(GameManager), method => method.Name == nameof(GameManager.AddToCamera) || method.Name == nameof(GameManager.RemoveFromCamera));
            Add(found, typeof(UIBossHUD), method => method.Name != nameof(UIBossHUD.OnBossHit));

            List<MethodInfo> sorted = new List<MethodInfo>(found);
            sorted.Sort((a, b) => string.CompareOrdinal(Describe(a), Describe(b)));
            return sorted;
        }

        private static bool IsEffectBase(Type type) => typeof(VFXParticle).IsSubclassOf(type) && type.IsSubclassOf(typeof(MonoBehaviour)) &&
            type.Assembly == typeof(VFXParticle).Assembly && type.Name.StartsWith("VFX");

        private static void Add(HashSet<MethodInfo> found, Type type, Predicate<MethodInfo> wanted)
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || method.IsAbstract || method.IsGenericMethodDefinition || type.IsGenericTypeDefinition ||
                    Excluded.Contains(method.Name) || !wanted(method)) continue;
                // Readers and routines: a routine's effects are seen one by one while the brain runs it.
                bool returnsObject = typeof(UnityEngine.Object).IsAssignableFrom(method.ReturnType);
                bool returnsSound = method.ReturnType == typeof(FMOD.Studio.EventInstance);
                if (method.ReturnType != typeof(void) && !returnsSound && !(returnsObject && !method.Name.StartsWith("Get"))) continue;
                found.Add(method);
            }
        }

        private static string Describe(MethodInfo method) => method.DeclaringType.FullName + "::" + method;

        private static Dictionary<MethodBase, ushort> Index()
        {
            var indices = new Dictionary<MethodBase, ushort>();
            for (int i = 0; i < Methods.Count; i++) indices.Add(Methods[i], (ushort)i);
            return indices;
        }
    }
}
