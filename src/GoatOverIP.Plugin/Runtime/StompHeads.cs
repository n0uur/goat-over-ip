using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The golden head that hovers over a player and drops (EnemyDropper). It picks the nearest player and rolls how long it rests and hunts,
    // so two machines soon disagree. The host's decides; between those moments the guest's runs by the same clock on its own.
    internal static class StompHeads
    {
        private enum Order : byte { Wake = 1, Lift, Lock, Hover }

        private sealed class Head
        {
            public EnemyDropper Body;
            // Where the room put it, the same on both machines.
            public Vector2 Origin;
            public EnemyDropper.DropperState Before;
            public float NextHover;
            // Guest.
            public readonly Queue<KeyValuePair<Order, Vector3>> Orders = new Queue<KeyValuePair<Order, Vector3>>();
            public Vector3? Hover;
            public float WaitingSince;
        }

        private const float HoverInterval = 1f / 15f, Patience = 2f;
        private static readonly List<Head> Heads = new List<Head>();
        private static readonly AccessTools.FieldRef<EnemyDropper, EnemyDropper.DropperState> State =
            AccessTools.FieldRefAccess<EnemyDropper, EnemyDropper.DropperState>("dropperState");
        private static readonly Action<EnemyDropper, EnemyDropper.DropperState> Set =
            AccessTools.MethodDelegate<Action<EnemyDropper, EnemyDropper.DropperState>>(AccessTools.Method(typeof(EnemyDropper), "SetDropperState"));
        private static readonly Action<EnemyDropper> Reticle =
            AccessTools.MethodDelegate<Action<EnemyDropper>>(AccessTools.Method(typeof(EnemyDropper), "PlayTargetReticle"));
        private static readonly Action<EnemyDropper, bool> Asleep =
            AccessTools.MethodDelegate<Action<EnemyDropper, bool>>(AccessTools.Method(typeof(EnemyDropper), "UpdateAsleep"));
        private static bool _ordered;

        private static EncounterSyncService Encounter => Plugin.Runtime?.EncounterSync;
        private static bool Connected => Plugin.Runtime?.Session?.IsActive == true && Plugin.Runtime.Session.HasRemotePlayers;

        /// <summary>For the trial: every head's state and place.</summary>
        internal static string Describe()
        {
            var text = new List<string>();
            foreach (Head head in Heads) if (head.Body != null) text.Add($"{head.Origin.x:F1},{head.Origin.y:F1} {State(head.Body)} at {head.Body.transform.position.x:F2},{head.Body.transform.position.y:F2}");
            return string.Join("; ", text);
        }

        internal static void Add(EnemyDropper body)
        {
            Heads.RemoveAll(head => head.Body == null);
            Heads.Add(new Head { Body = body, Origin = body.transform.position, Before = EnemyDropper.DropperState.asleep });
        }

        private static Head Find(EnemyDropper body) => Heads.Find(head => head.Body == body);

        // ---------------- HOST ----------------

        internal static void AfterUpdate(EnemyDropper body)
        {
            if (!Connected || !Plugin.Runtime.Session.IsHost || Encounter.Room == 0) return;
            Head head = Find(body);
            if (head == null) return;
            EnemyDropper.DropperState now = State(body), before = head.Before;
            head.Before = now;
            if (now == before)
            {
                if (now != EnemyDropper.DropperState.scanning || Time.unscaledTime < head.NextHover) return;
                head.NextHover = Time.unscaledTime + HoverInterval;
                Send(head, Order.Hover);
            }
            else if (before == EnemyDropper.DropperState.asleep) Send(head, Order.Wake);
            else if (before == EnemyDropper.DropperState.onFloor && now == EnemyDropper.DropperState.lifting) Send(head, Order.Lift);
            else if (now == EnemyDropper.DropperState.locked) Send(head, Order.Lock);
        }

        private static void Send(Head head, Order order)
        {
            NetWriter w = Encounter.Begin(EncounterMessage.StompHead, 40);
            w.WriteByte((byte)order);
            w.WriteSingle(head.Origin.x);
            w.WriteSingle(head.Origin.y);
            EncounterValues.Write(w, head.Body.transform.position);
            Encounter.Send(w);
        }

        // ---------------- GUEST ----------------

        internal static void Receive(NetReader r)
        {
            var order = (Order)r.ReadByte();
            var origin = new Vector2(r.ReadSingle(), r.ReadSingle());
            Vector3 place = EncounterValues.ReadVector3(r);
            Head head = null;
            float best = 0.5f;
            foreach (Head one in Heads)
            {
                if (one.Body == null || !one.Body.isActiveAndEnabled) continue;
                float distance = Vector2.Distance(one.Origin, origin);
                if (distance >= best) continue;
                best = distance;
                head = one;
            }
            if (head == null) return;
            if (order == Order.Hover) head.Hover = place;
            else
            {
                if (head.Orders.Count == 0) head.WaitingSince = Time.time;
                head.Orders.Enqueue(new KeyValuePair<Order, Vector3>(order, place));
            }
        }

        private static bool Follows(EnemyDropper body, out Head head)
        {
            head = null;
            return !_ordered && Connected && Plugin.Runtime.Session.IsClient && Encounter.Following && Encounter.Room != 0 && (head = Find(body)) != null;
        }

        /// <summary>Before the parts of the native clock that decide something. False: the host's word is awaited instead.</summary>
        internal static bool BeforeDecision(EnemyDropper body)
        {
            if (!Follows(body, out Head head)) return true;
            EnemyDropper.DropperState state = State(body);
            if (state == EnemyDropper.DropperState.scanning && head.Hover.HasValue)
                body.transform.position = Vector3.Lerp(body.transform.position, head.Hover.Value, 1f - Mathf.Exp(-12f * Time.deltaTime));
            if (head.Orders.Count == 0)
            {
                // This player came while it was already hunting.
                if (state == EnemyDropper.DropperState.asleep && head.Hover.HasValue) Set(body, EnemyDropper.DropperState.lifting);
                return false;
            }
            KeyValuePair<Order, Vector3> next = head.Orders.Peek();
            bool fits = next.Key == Order.Wake ? state == EnemyDropper.DropperState.asleep
                : next.Key == Order.Lift ? state == EnemyDropper.DropperState.onFloor
                : state == EnemyDropper.DropperState.scanning;
            if (!fits && Time.time - head.WaitingSince < Patience) return false;
            head.Orders.Dequeue();
            head.WaitingSince = Time.time;
            if (!fits)
            {
                if (state == EnemyDropper.DropperState.asleep) Set(body, EnemyDropper.DropperState.lifting);
                return false;
            }
            switch (next.Key)
            {
                case Order.Wake:
                    _ordered = true;
                    try { Asleep(body, true); }
                    finally { _ordered = false; }
                    break;
                case Order.Lift:
                    head.Hover = null;
                    Set(body, EnemyDropper.DropperState.lifting);
                    break;
                case Order.Lock:
                    // The shadow and the ring lie where it will land, and it does not move from here on.
                    body.transform.position = next.Value;
                    Reticle(body);
                    Set(body, EnemyDropper.DropperState.locked);
                    break;
            }
            return false;
        }
    }
}
