using System;
using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    public enum HitValidationResult : byte
    {
        Valid = 0,
        RoomMismatch = 1,
        TargetMissingOrDead = 2,
        InvalidDamage = 3,
        OutOfRange = 4,
        RateLimited = 5,
        TargetInvulnerable = 6
    }

    public sealed class CombatValidator
    {
        public const float MaxPlausibleSingleHitDamage = 500f;
        public const float MaxMeleeRange = 12f;
        public const float MaxRangedRange = 42f;
        public const int MaxHitsPerSecondPerPlayer = 90;

        private readonly Dictionary<byte, Queue<double>> _hitTimestamps = new Dictionary<byte, Queue<double>>();

        public HitValidationResult ValidateHitClaim(
            byte playerId,
            uint claimRoom,
            uint activeRoom,
            bool targetExistsAndAlive,
            bool targetInvulnerable,
            float claimedDamage,
            float distanceToTarget,
            bool isRanged,
            double nowSeconds,
            out float clampedDamage)
        {
            clampedDamage = 0f;

            if (claimRoom != activeRoom || activeRoom == 0)
            {
                return HitValidationResult.RoomMismatch;
            }

            if (!targetExistsAndAlive)
            {
                return HitValidationResult.TargetMissingOrDead;
            }

            // The client's copy may lag behind a boss that just became untouchable.
            if (targetInvulnerable)
            {
                return HitValidationResult.TargetInvulnerable;
            }

            if (float.IsNaN(claimedDamage) || float.IsInfinity(claimedDamage) || claimedDamage < 0f)
            {
                return HitValidationResult.InvalidDamage;
            }

            float maxRange = isRanged ? MaxRangedRange : MaxMeleeRange;
            if (float.IsNaN(distanceToTarget) || distanceToTarget > maxRange)
            {
                return HitValidationResult.OutOfRange;
            }

            if (!_hitTimestamps.TryGetValue(playerId, out Queue<double> q))
            {
                q = new Queue<double>();
                _hitTimestamps[playerId] = q;
            }

            while (q.Count > 0 && nowSeconds - q.Peek() > 1.0)
            {
                q.Dequeue();
            }

            if (q.Count >= MaxHitsPerSecondPerPlayer)
            {
                return HitValidationResult.RateLimited;
            }

            q.Enqueue(nowSeconds);
            clampedDamage = Math.Min(claimedDamage, MaxPlausibleSingleHitDamage);
            return HitValidationResult.Valid;
        }

        public void Reset() => _hitTimestamps.Clear();
    }
}
