using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    /// <summary>
    /// Which items on the ground still exist and who may have them. The host's ledger decides every pickup;
    /// the client keeps one to recognise repeated and outdated announcements.
    /// </summary>
    public sealed class LootLedger
    {
        private readonly HashSet<int> _open = new HashSet<int>();
        private readonly HashSet<int> _closed = new HashSet<int>();
        // Given to the partner, who has not confirmed adding them to the shared inventory yet.
        private readonly Dictionary<int, LootItem> _unsettled = new Dictionary<int, LootItem>();
        private int _next = 1;

        /// <summary>Never repeated, not even after a disconnect.</summary>
        public int NextId(bool host) => host ? _next++ : -_next++;

        /// <summary>
        /// Whether the sender may announce this id: its own, or one we know because it lay there before we left the room.
        /// </summary>
        public bool MayAnnounce(int id, bool senderIsHost) => id > 0 == senderIsHost || _open.Contains(id) || _closed.Contains(id);

        /// <summary>False when the item was already announced or is already gone.</summary>
        public bool Add(int id) => !_closed.Contains(id) && _open.Add(id);

        public bool IsOpen(int id) => _open.Contains(id);

        public bool IsClosed(int id) => _closed.Contains(id);

        /// <summary>The first taker gets it. Works for items lying in a room the host has left.</summary>
        public LootOutcome Take(int id)
        {
            if (_open.Remove(id))
            {
                _closed.Add(id);
                return LootOutcome.Granted;
            }
            return _closed.Contains(id) ? LootOutcome.AlreadyTaken : LootOutcome.Unknown;
        }

        /// <summary>The item vanished, or the other side reports it taken. False when that was already known.</summary>
        public bool Close(int id)
        {
            bool known = _open.Remove(id);
            _closed.Add(id);
            return known;
        }

        public void Owe(LootItem item) => _unsettled[item.Id] = item;

        public void Settle(int id) => _unsettled.Remove(id);

        /// <summary>
        /// The partner is gone. Returns what they were given but never banked; everything still open stays on the ground
        /// for whoever is left, under new ids once somebody joins again.
        /// </summary>
        public List<LootItem> Disconnect()
        {
            List<LootItem> owed = new List<LootItem>(_unsettled.Values);
            _unsettled.Clear();
            _open.Clear();
            _closed.Clear();
            return owed;
        }
    }

    /// <summary>Host-side record of single-use scene objects: chests, reward choices, statues, tarot tables, gifts.</summary>
    public sealed class PlaceLedger
    {
        private struct Use
        {
            public WeaponRoomScope Scope;
            public LootPlace Place;
            public byte Player;
            public double At;
        }

        /// <summary>
        /// Outside a dungeon the same spot offers something new another day, so a use only blocks the partner's
        /// simultaneous one there.
        /// </summary>
        public const double OutsideRunSeconds = 10.0;

        /// <summary>Two choices next to each other share their hierarchy names but never stand this close.</summary>
        public const float SameSpotDistance = 0.75f;

        private readonly List<Use> _uses = new List<Use>();

        public LootOutcome Take(WeaponRoomScope scope, LootPlace place, byte player, double now)
        {
            for (int i = _uses.Count - 1; i >= 0; i--)
            {
                Use use = _uses[i];
                if (use.Scope.Run.Seed == 0 && now - use.At > OutsideRunSeconds)
                {
                    _uses.RemoveAt(i);
                    continue;
                }
                if (!use.Scope.Equals(scope) || !SameSpot(use.Place, place)) continue;
                // Whoever has it may press again: vanilla lets an interrupted tarot reading start over.
                return use.Player == player ? LootOutcome.Granted : LootOutcome.AlreadyTaken;
            }
            _uses.Add(new Use { Scope = scope, Place = place, Player = player, At = now });
            return LootOutcome.Granted;
        }

        /// <summary>What a player entering this dungeon room has to find used up.</summary>
        public IEnumerable<LootPlace> Taken(WeaponRoomScope scope)
        {
            if (scope.Run.Seed == 0) yield break;
            for (int i = 0; i < _uses.Count; i++)
            {
                if (_uses[i].Scope.Equals(scope)) yield return _uses[i].Place;
            }
        }

        public static bool SameSpot(in LootPlace a, in LootPlace b)
        {
            float dx = a.X - b.X;
            float dy = a.Y - b.Y;
            return a.Type == b.Type && a.Path == b.Path && dx * dx + dy * dy <= SameSpotDistance * SameSpotDistance;
        }

        /// <summary>Index of the candidate that is this place, or -1.</summary>
        public static int Match(in LootPlace place, IReadOnlyList<LootPlace> candidates)
        {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                LootPlace candidate = candidates[i];
                if (!SameSpot(candidate, place)) continue;
                float dx = candidate.X - place.X;
                float dy = candidate.Y - place.Y;
                float distance = dx * dx + dy * dy;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return best;
        }
    }

    /// <summary>Host-side sale desk. A slot is sold once until it is stocked again, and only while the shared purse covers it.</summary>
    public sealed class ShopLedger
    {
        private readonly HashSet<string> _sold = new HashSet<string>();
        // Coins promised to a partner's purchase whose payment has not reached the shared purse yet.
        private int _reserved;
        private int _reservedType;
        private double _reservedUntil;

        public const double PaymentSeconds = 1.0;

        public static string Key(WeaponRoomScope scope, LootPlace shop, int slot) => $"{scope}|{shop.Path}|{shop.X:F0},{shop.Y:F0}|{slot}";

        public LootOutcome Sell(string slot, int costType, int cost, int purse, bool toPartner, double now)
        {
            if (_sold.Contains(slot)) return LootOutcome.AlreadyTaken;
            int promised = now < _reservedUntil && _reservedType == costType ? _reserved : 0;
            if (cost < 0 || purse - promised < cost) return LootOutcome.CannotAfford;
            _sold.Add(slot);
            if (toPartner)
            {
                _reserved = cost;
                _reservedType = costType;
                _reservedUntil = now + PaymentSeconds;
            }
            return LootOutcome.Granted;
        }

        public void Restock(string slot) => _sold.Remove(slot);
    }

    /// <summary>Accepts each of the partner's relic activations once and only while they can have that relic.</summary>
    public sealed class RelicGate
    {
        private int _last;

        public bool Accept(in RelicUse use, WeaponRoomScope current, int partnerRelic, bool anyRelicAllowed, bool knockedOut)
        {
            if (use.Sequence <= _last) return false;
            _last = use.Sequence;
            return !knockedOut && use.Scope.Equals(current) && (anyRelicAllowed || use.Relic == partnerRelic);
        }

        public void Reset() => _last = 0;
    }

    public static class LootRules
    {
        /// <summary>A magnet pulls from 7 units and a cleared room from 100; the walk to anything else is shorter than this.</summary>
        public const float MaxReach = 12f;

        /// <summary>An item resting against the partner this long is theirs: each game may think the other one is closer.</summary>
        public const float YieldSeconds = 0.6f;

        public const float ClaimTimeoutSeconds = 4f;

        public static bool InReach(float distance, float magnetDistance) => distance <= Math.Max(MaxReach, magnetDistance + 5f);

        /// <summary>Same place, same moment, same purpose: same dice in both games.</summary>
        public static int Seed(string location, int runSeed, int day, int roomX, int roomY, string path, string purpose)
        {
            uint hash = 2166136261;
            hash = Mix(hash, location);
            hash = Mix(hash, runSeed != 0 ? runSeed : day);
            hash = Mix(hash, roomX);
            hash = Mix(hash, roomY);
            hash = Mix(hash, path);
            hash = Mix(hash, purpose);
            return (int)hash;
        }

        // string.GetHashCode differs between two processes on newer runtimes.
        private static uint Mix(uint hash, string text)
        {
            for (int i = 0; i < text.Length; i++) hash = (hash ^ text[i]) * 16777619;
            return (hash ^ 0xFF) * 16777619;
        }

        private static uint Mix(uint hash, int value)
        {
            for (int shift = 0; shift < 32; shift += 8) hash = (hash ^ (uint)(value >> shift & 0xFF)) * 16777619;
            return hash;
        }

        /// <summary>Cards the avatar must lose and gain to hold what the partner holds. Copies of one card count.</summary>
        public static void DiffCards(IReadOnlyList<LootCard> shown, IReadOnlyList<LootCard> wanted, List<LootCard> removed, List<LootCard> added)
        {
            removed.Clear();
            added.Clear();
            added.AddRange(wanted);
            for (int i = 0; i < shown.Count; i++)
            {
                if (!added.Remove(shown[i])) removed.Add(shown[i]);
            }
        }
    }
}
