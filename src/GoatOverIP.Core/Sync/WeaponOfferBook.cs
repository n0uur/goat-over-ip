using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    /// <summary>
    /// Host-side record of what each podium offers and who took it. Every claim is decided here,
    /// so a podium or dropped weapon can only ever go to one player.
    /// </summary>
    public sealed class WeaponOfferBook
    {
        private readonly Dictionary<int, WeaponOffer> _offers = new Dictionary<int, WeaponOffer>();
        private readonly Dictionary<int, WeaponDrop> _drops = new Dictionary<int, WeaponDrop>();

        public bool TryGetOffer(int id, out WeaponOffer offer) => _offers.TryGetValue(id, out offer);

        /// <summary>Records the podium's current native state. The taker is kept. Returns true when partners need an update.</summary>
        public bool Observe(WeaponOffer offer)
        {
            if (_offers.TryGetValue(offer.Id, out WeaponOffer known))
            {
                offer.TakenBy = known.TakenBy;
                if (known.SameContent(offer)) return false;
            }
            else
            {
                offer.TakenBy = WeaponOffer.NotTaken;
            }
            _offers[offer.Id] = offer;
            return true;
        }

        public bool MarkTaken(int id, byte playerId)
        {
            if (!_offers.TryGetValue(id, out WeaponOffer offer) || offer.TakenBy != WeaponOffer.NotTaken) return false;
            offer.TakenBy = playerId;
            _offers[id] = offer;
            return true;
        }

        /// <summary>Undoes a grant that the native podium then refused.</summary>
        public void Release(int id)
        {
            if (!_offers.TryGetValue(id, out WeaponOffer offer)) return;
            offer.TakenBy = WeaponOffer.NotTaken;
            _offers[id] = offer;
        }

        public bool RemoveOffer(int id) => _offers.Remove(id);
        public void AddDrop(WeaponDrop drop) => _drops[drop.Id] = drop;
        public bool RemoveDrop(int id) => _drops.Remove(id);

        /// <summary>Decides a claim and commits it when granted.</summary>
        public WeaponClaimResult Claim(WeaponClaim claim, WeaponRoomScope current, byte playerId, bool playerIsLamb)
        {
            WeaponClaimResult result = new WeaponClaimResult
            {
                ClaimId = claim.ClaimId,
                TargetId = claim.TargetId,
                Action = claim.Action,
                Item = claim.Item,
                Level = claim.Level
            };

            if (!claim.Scope.Equals(current))
            {
                result.Outcome = WeaponClaimOutcome.OutOfScope;
                return result;
            }

            switch (claim.Action)
            {
                case WeaponClaimAction.TakeOffer:
                case WeaponClaimAction.RerollOffer:
                    if (!_offers.TryGetValue(claim.TargetId, out WeaponOffer offer))
                    {
                        result.Outcome = WeaponClaimOutcome.Unknown;
                        return result;
                    }
                    result.Kind = offer.Kind;
                    result.Outcome = JudgeOffer(claim, offer, playerIsLamb);
                    if (result.Outcome == WeaponClaimOutcome.Granted && claim.Action == WeaponClaimAction.TakeOffer)
                    {
                        MarkTaken(claim.TargetId, playerId);
                    }
                    return result;

                case WeaponClaimAction.TakeDrop:
                case WeaponClaimAction.RecycleDrop:
                    if (!_drops.TryGetValue(claim.TargetId, out WeaponDrop drop))
                    {
                        result.Outcome = WeaponClaimOutcome.AlreadyTaken;
                        return result;
                    }
                    _drops.Remove(claim.TargetId);
                    result.Kind = drop.Kind;
                    result.Item = drop.Item;
                    result.Level = drop.Level;
                    result.Outcome = WeaponClaimOutcome.Granted;
                    return result;

                default:
                    result.Outcome = WeaponClaimOutcome.Unknown;
                    return result;
            }
        }

        private static WeaponClaimOutcome JudgeOffer(in WeaponClaim claim, in WeaponOffer offer, bool playerIsLamb)
        {
            if (!offer.IsOpen) return WeaponClaimOutcome.AlreadyTaken;
            if (offer.Item != claim.Item || offer.Level != claim.Level) return WeaponClaimOutcome.StaleOffer;
            if (playerIsLamb ? offer.GoatOnly : offer.LambOnly) return WeaponClaimOutcome.WrongPlayer;
            if (claim.Action == WeaponClaimAction.RerollOffer && !offer.CanReroll) return WeaponClaimOutcome.NotAllowed;
            return WeaponClaimOutcome.Granted;
        }
    }

    public static class WeaponRules
    {
        /// <summary>Podiums slide 1.5 units apart when the Goat joins, so peers may see slightly different positions.</summary>
        public const float MaxMatchDistance = 2.5f;

        /// <summary>Longer than any native pick-up routine, so a pick in progress is never mistaken for an unarmed player.</summary>
        public const double CatchUpDelaySeconds = 6.0;

        /// <summary>For a partner who only just arrived and so cannot be in the middle of a pick.</summary>
        public const double ArrivalCatchUpDelaySeconds = 1.0;

        /// <summary>Index of the local podium an offer belongs to, or -1. Candidates with a null path are already bound.</summary>
        public static int MatchOffer(in WeaponOffer offer, IReadOnlyList<WeaponOffer> candidates)
        {
            int best = -1;
            float bestDistance = MaxMatchDistance * MaxMatchDistance;
            for (int i = 0; i < candidates.Count; i++)
            {
                WeaponOffer candidate = candidates[i];
                if (candidate.Path == null || candidate.Path != offer.Path) continue;
                float dx = candidate.X - offer.X;
                float dy = candidate.Y - offer.Y;
                float distance = dx * dx + dy * dy;
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
            return best;
        }

        /// <summary>
        /// Vanilla copies the Lamb's gear to a Goat who joins after the opening room. Returns the slots to copy;
        /// a slot stays empty while the partner can still choose it from a podium.
        /// </summary>
        public static bool TryGetCatchUp(
            WeaponLoadout host,
            WeaponLoadout partner,
            bool weaponOfferOpen,
            bool curseOfferOpen,
            double secondsSincePartnerActivity,
            out WeaponLoadout gear,
            bool justArrived = false)
        {
            gear = new WeaponLoadout { Weapon = WeaponLoadout.NoEquipment, Curse = WeaponLoadout.NoEquipment };
            if (secondsSincePartnerActivity < (justArrived ? ArrivalCatchUpDelaySeconds : CatchUpDelaySeconds)) return false;

            if (partner.Weapon == WeaponLoadout.NoEquipment && !weaponOfferOpen)
            {
                gear.Weapon = host.Weapon;
                gear.WeaponLevel = host.WeaponLevel;
            }
            if (partner.Curse == WeaponLoadout.NoEquipment && !curseOfferOpen)
            {
                gear.Curse = host.Curse;
                gear.CurseLevel = host.CurseLevel;
            }
            return gear.Weapon != WeaponLoadout.NoEquipment || gear.Curse != WeaponLoadout.NoEquipment;
        }
    }
}
