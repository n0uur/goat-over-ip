using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Whose code is running. On the host everything an enemy's brain does to the world is mirrored to the client,
    // so the native entry points have to know that an enemy's brain is what called them.
    internal static class EncounterContext
    {
        // Host: enemy AI is executing right now, and nothing below it is repeated by the client on its own.
        public static bool BrainRunning { get; private set; }

        // Client: a replicated event is being applied. The interceptors must let it through.
        public static bool Applying { get; private set; }

        public readonly struct Scope : IDisposable
        {
            private readonly bool _brain;
            private readonly bool _applying;

            internal Scope(bool brain, bool applying)
            {
                _brain = brain;
                _applying = applying;
            }

            public void Dispose()
            {
                BrainRunning = _brain;
                Applying = _applying;
            }
        }

        public static Scope Brain() => Enter(true, Applying);
        // The client runs the nested code by itself.
        public static Scope Unmirrored() => Enter(false, Applying);
        public static Scope Apply() => Enter(false, true);

        private static Scope Enter(bool brain, bool applying)
        {
            Scope previous = new Scope(BrainRunning, Applying);
            BrainRunning = brain;
            Applying = applying;
            return previous;
        }

        // Enemy logic that lives in components without a UnitObject of their own.
        private static readonly HashSet<Type> HelperBrains = new HashSet<Type>
        {
            typeof(SpiderNest), typeof(BreakableSpiderNest), typeof(EnemyStealth), typeof(WolfArmParasite),
            typeof(YngyaChunk), typeof(WolfBossArm), typeof(EnemyDeathCatEyesManager), typeof(EnemyExecutionerBoss),
            typeof(EnemyForestMushroom), typeof(MonsterHive), typeof(EnemySpawningEnemies), typeof(FleshEgg),
            typeof(GuardianPetController), typeof(GuardianPetWhirlwindChild)
        };

        // Waves are decided by the host as well, but what they spawn is registered enemy by enemy.
        private static bool IsWave(Type type) => type == typeof(EnemyRounds) || type == typeof(EnemyRoundsRandom);

        public static bool IsHelperBrain(Type type) => HelperBrains.Contains(type);

        // Every Update and FixedUpdate that belongs to an enemy brain.
        public static IEnumerable<MethodBase> BrainUpdates()
        {
            foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(UnitObject).Assembly))
            {
                bool unit = typeof(UnitObject).IsAssignableFrom(type);
                if (!unit && !HelperBrains.Contains(type) && type != typeof(EnemyRoundsRandom)) continue;
                foreach (string name in new[] { "Update", "FixedUpdate" })
                {
                    MethodInfo method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
                    if (method != null && !method.IsAbstract) yield return method;
                }
            }
            // The only LateUpdate that makes decisions instead of adjusting visuals.
            yield return AccessTools.DeclaredMethod(typeof(EnemyReviver), "LateUpdate", Type.EmptyTypes);
        }

        // The object whose AI a coroutine belongs to, or null when it is not enemy AI. Bosses like to run
        // their routines on the GameManager, so the enumerator's own "this" counts too.
        public static MonoBehaviour BrainOf(MonoBehaviour host, IEnumerator routine)
        {
            if (host is UnitObject || HelperBrains.Contains(host.GetType()) || IsWave(host.GetType())) return host;
            Type declaring = routine.GetType().DeclaringType;
            if (declaring == null || !(typeof(UnitObject).IsAssignableFrom(declaring) || HelperBrains.Contains(declaring))) return null;
            return OwnerField(routine.GetType())?.GetValue(routine) as MonoBehaviour;
        }

        public static bool IsWave(MonoBehaviour brain) => IsWave(brain.GetType());

        private static readonly Dictionary<Type, FieldInfo> OwnerFields = new Dictionary<Type, FieldInfo>();

        private static FieldInfo OwnerField(Type routine)
        {
            if (!OwnerFields.TryGetValue(routine, out FieldInfo field))
            {
                field = AccessTools.DeclaredField(routine, "<>4__this");
                OwnerFields.Add(routine, field);
            }
            return field;
        }

        // ---------------- COROUTINES ----------------

        private static readonly ConditionalWeakTable<IEnumerator, ScopedRoutine> Wrapped = new ConditionalWeakTable<IEnumerator, ScopedRoutine>();

        // Host: every step of the routine runs as enemy AI.
        public static IEnumerator WrapBrain(IEnumerator routine) => Wrap(routine, null);

        // Client: every step repeats story and progress changes the host already made.
        public static IEnumerator WrapQuiet(IEnumerator routine, Func<IDisposable> quiet) => Wrap(routine, quiet);

        private static IEnumerator Wrap(IEnumerator routine, Func<IDisposable> quiet)
        {
            if (routine is ScopedRoutine) return routine;
            if (Wrapped.TryGetValue(routine, out ScopedRoutine wrapper)) return wrapper;
            wrapper = new ScopedRoutine(routine, quiet);
            Wrapped.Add(routine, wrapper);
            return wrapper;
        }

        // StopCoroutine is called with the enumerator the game knows.
        public static IEnumerator WrapperOf(IEnumerator routine) =>
            routine != null && Wrapped.TryGetValue(routine, out ScopedRoutine wrapper) ? wrapper : routine;

        private sealed class ScopedRoutine : IEnumerator
        {
            private readonly IEnumerator _routine;
            private readonly Func<IDisposable> _quiet;

            public ScopedRoutine(IEnumerator routine, Func<IDisposable> quiet)
            {
                _routine = routine;
                _quiet = quiet;
            }

            // Unity runs a yielded enumerator without going through StartCoroutine.
            public object Current => _routine.Current is IEnumerator nested && !(nested is CustomYieldInstruction)
                ? Wrap(nested, _quiet)
                : _routine.Current;

            public bool MoveNext()
            {
                if (_quiet != null)
                    using (_quiet()) return _routine.MoveNext();
                using (Brain()) return _routine.MoveNext();
            }

            public void Reset() => _routine.Reset();
        }
    }
}
