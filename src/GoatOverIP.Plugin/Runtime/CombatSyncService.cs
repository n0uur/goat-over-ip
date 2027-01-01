using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using HarmonyLib;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Damage, knockouts and hearts. Two rules keep it fair and single: a player is only hurt on their own machine,
    // against what their own screen shows, and an enemy only on the host's.
    public sealed class CombatSyncService
    {
        // A native knockout plays for a second before the player can move again.
        private const float KnockoutAnimation = 1.2f;
        // Unreliable state from before a knockout or revive may still arrive after it.
        private const float StateGrace = 0.75f;
        private const float HitTolerance = 1.5f;
        // Marks strikes a tarot card answers a blow with. They happen only where the struck player is,
        // unlike relic strikes, which share the native flag and run on both machines.
        private const Health.AttackFlags Reaction = (Health.AttackFlags)0x1000;

        private static readonly AccessTools.FieldRef<PlayerSpells, Vector3> SpellTarget =
            AccessTools.FieldRefAccess<PlayerSpells, Vector3>("targetPosition");
        private static readonly AccessTools.FieldRef<PlayerSpells, float> SpellCharge =
            AccessTools.FieldRefAccess<PlayerSpells, float>("chargeTimer");
        private static readonly AccessTools.FieldRef<PlayerSpells, Health> SpellAim =
            AccessTools.FieldRefAccess<PlayerSpells, Health>("AimTarget");
        private static readonly Func<PlayerSpells, float, Vector3> MouseTarget = AccessTools.MethodDelegate<Func<PlayerSpells, float, Vector3>>(
            AccessTools.Method(typeof(PlayerSpells), "GetTargetWithMouse"));
        private static readonly Action<PlayerWeapon, float> SetTimeOfAttack = AccessTools.MethodDelegate<Action<PlayerWeapon, float>>(
            AccessTools.PropertySetter(typeof(PlayerWeapon), nameof(PlayerWeapon.TimeOfAttack)));
        private delegate void NativeDeath(PlayerController player, GameObject attacker, Vector3 location, Health victim,
            Health.AttackTypes type, Health.AttackFlags flags);
        private static readonly NativeDeath Die = AccessTools.MethodDelegate<NativeDeath>(
            AccessTools.Method(typeof(PlayerController), "OnDie"));

        private readonly FileLogger _log;
        private readonly SessionState _session;
        private readonly Action<byte[], DeliveryMode> _sendToHostOrBroadcast;
        private readonly Action<string> _showToast;

        public CombatValidator Validator { get; } = new CombatValidator();

        public bool IsApplyingKnockoutFromNet { get; private set; }
        public bool IsApplyingReviveFromNet { get; private set; }

        // The enemy whose Health.DealDamage is running right now, and whether it died in there.
        private Health _victim;
        private bool _victimDied;
        // Client: a hit of the host is being repeated.
        private bool _repeating;
        private Health _repeatVictim;
        // Poison ticks and queued hits run from here with the attacker they were given back then.
        private Health _updating;
        // The partner's confirmed hit is being applied with their avatar as the attacker.
        private bool _applyingPartnerHit;

        private readonly KnockoutArbiter _arbiter = new KnockoutArbiter();
        private bool _runOver;
        private bool _runOverPlayed;
        private float _runOverAt;
        private float _localDownAt;
        private float _ignorePartnerStateUntil;

        private EncounterSyncService Encounter => Plugin.Runtime.EncounterSync;
        private PlayerFarming Local => Plugin.Runtime?.RemotePlayers?.LocalPlayer;
        private PlayerFarming Partner => Plugin.Runtime?.RemotePlayers?.RemotePlayer;
        private bool Connected => _session.IsActive && _session.Phase == ConnectionPhase.InGame && _session.HasRemotePlayers;
        private byte PartnerId => _session.IsHost ? ProtocolConstants.FirstClientPlayerId : ProtocolConstants.HostPlayerId;

        public CombatSyncService(
            FileLogger log,
            SessionState session,
            Action<byte[], DeliveryMode> sendToHostOrBroadcast,
            Action<int, byte[], DeliveryMode> sendToPeer,
            Action<string> showToast)
        {
            _ = sendToPeer;
            _log = log;
            _session = session;
            _sendToHostOrBroadcast = sendToHostOrBroadcast;
            _showToast = showToast;
            Health.OnDieAny += OnAnyDeath;
        }

        public void Reset()
        {
            Validator.Reset();
            PlayerFarming local = Local;
            // The partner left, so nobody is there to revive this player.
            bool stranded = local != null && local.IsKnockedOut && !_runOverPlayed;
            ClearRunState();
            if (stranded) Wake(local, null, 2f);
        }

        // Rooms are told apart by EncounterSyncService; a new one only restarts the claim budget.
        public void ClearRoomEnemyRegistry() => Validator.Reset();

        private void ClearRunState()
        {
            if (_runOver && !_session.IsHost && HUD_Manager.Instance != null) HUD_Manager.Instance.ShowBW(0.5f, 1f, 0f);
            if (_greyLamb != null) ShowGreyLamb(false);
            _arbiter.Clear();
            _runOver = _runOverPlayed = _musicDue = false;
        }

        private void OnAnyDeath(Health victim)
        {
            if (victim == _victim) _victimDied = true;
        }

        // Native death routines are allowed to start on both machines while this is true.
        internal bool IsDyingNow(Health health) => health == _victim && health.HP <= 0f && !health.invincible;

        // ---------------- WHO DID IT ----------------

        private static PlayerFarming PlayerOf(GameObject attacker)
        {
            if (attacker == null) return null;
            PlayerFarming player = attacker.GetComponentInParent<PlayerFarming>();
            if (player != null) return player;
            GameObject owner = Health.GetSpellOwner(attacker);
            return owner != null ? owner.GetComponent<PlayerFarming>() : null;
        }

        private static HitSource SourceOf(GameObject attacker)
        {
            if (attacker == null) return HitSource.Nobody;
            PlayerFarming player = PlayerOf(attacker);
            return player == null ? HitSource.World : player.isLamb ? HitSource.Host : HitSource.Client;
        }

        // Relics run natively on both machines through the avatar, and the host's run is the one that hurts.
        private static bool IsRelicEffect(Health.AttackFlags flags) =>
            (flags & Health.AttackFlags.DoesntChargeRelics) != 0 || Plugin.Runtime.LootSync.IsRunningRemoteRelic;

        // ---------------- HEALTH.DEALDAMAGE ----------------

        internal struct DamageState
        {
            public bool Entered;
            public bool EnemyHit;
            public bool PropHit;
            public Health PreviousVictim;
            public bool PreviousDied;
            public EncounterContext.Scope Scope;
            public UnityEngine.Random.State Random;
            public float Hp;
            public int EnemiesLeft;
        }

        // False: the native method does not run and reports `result`.
        internal bool BeforeDamage(Health victim, float damage, GameObject attacker, Vector3 location, Health.AttackTypes type,
            bool immediately, Health.AttackFlags flags, ref bool result, out DamageState state)
        {
            state = default;
            if (!Connected) return true;
            if (victim.isPlayer) return BeforePlayerDamage(victim, damage, attacker, location, type, immediately, flags, ref result, ref state);
            if (!EncounterSyncService.InDungeon) return BeforePropDamage(victim, attacker, ref result, ref state);
            if (_repeating && victim == _repeatVictim) return true;

            PlayerFarming by = PlayerOf(attacker);
            if (_session.IsClient && Encounter.IsPuppet(victim))
            {
                // Everything but this player's own hits is the host's business.
                result = true;
                if (_repeating) return false;
                bool own = by != null && by == Local;
                bool tarotKill = attacker == victim.gameObject && (flags & Health.AttackFlags.ForceKill) != 0;
                bool reaction = (flags & Reaction) != 0;
                if ((own || tarotKill) && (reaction || !IsRelicEffect(flags))) Claim(victim, damage, attacker, location, type, flags & ~Reaction);
                return false;
            }

            // The partner's avatar repeats swings and curses for show. The real hit arrives as a message.
            if (by != null && by == Partner && !_applyingPartnerHit && victim != _updating && !IsRelicEffect(flags))
            {
                result = true;
                return false;
            }

            // What enemies break is told by the host, whose enemies they are. Here they may stand a little elsewhere.
            if (_session.IsClient && by == null && !_applyingPartnerHit && victim.team == Health.Team.Neutral && !Encounter.IsWeapon(victim) && IsPuppets(attacker))
            {
                result = true;
                return false;
            }

            Enter(victim, ref state);
            if (Encounter.IsWeapon(victim) || victim.team == Health.Team.Neutral) state.PropHit = true;
            else state.EnemyHit = _session.IsHost;
            return true;
        }

        private bool IsPuppets(GameObject attacker)
        {
            if (attacker == null) return false;
            Health enemy = attacker.GetComponentInParent<Health>();
            if (enemy == null)
            {
                GameObject owner = Health.GetSpellOwner(attacker);
                enemy = owner != null ? owner.GetComponent<Health>() : null;
            }
            return enemy != null && Encounter.IsPuppet(enemy);
        }

        // Outside dungeons: grass, pots and the like. The partner's avatar walks and rolls here only for show, what it really breaks is
        // told by its own machine. Buildings, trees and rubble of the cult are StructureSyncService's.
        private bool BeforePropDamage(Health victim, GameObject attacker, ref bool result, ref DamageState state)
        {
            if (victim.team != Health.Team.Neutral || _applyingPartnerHit || victim.GetComponentInParent<Structure>() != null) return true;
            PlayerFarming by = PlayerOf(attacker);
            if (by == null) return true;
            if (by == Partner)
            {
                result = true;
                return false;
            }
            Enter(victim, ref state);
            state.PropHit = true;
            return true;
        }

        // Client: this player is being hurt right now, and their tarot cards strike back.
        private bool Reacting => _victim != null && _session.IsClient && _victim.isPlayer;

        internal void OnCreated(UnityEngine.Object clone)
        {
            // The native tentacle card forgets to name an owner, and then nobody would claim its hits.
            if (Reacting && clone is GameObject go && go.GetComponent<Tentacle>() is ISpellOwning tentacle) tentacle.SetOwner(_victim.gameObject);
        }

        internal void OnStrike(StrikeAbility strike)
        {
            if (Reacting) strike.AddAttackFlags(Reaction);
        }

        private void Enter(Health victim, ref DamageState state)
        {
            state.Entered = true;
            state.PreviousVictim = _victim;
            state.PreviousDied = _victimDied;
            state.Random = UnityEngine.Random.state;
            state.Hp = victim.HP;
            state.EnemiesLeft = Health.team2.Count;
            // The client repeats the hit, so nothing it causes is mirrored on top.
            state.Scope = EncounterContext.Unmirrored();
            _victim = victim;
            _victimDied = false;
        }

        internal void AfterDamage(Health victim, float damage, GameObject attacker, Vector3 location, Health.AttackTypes type,
            bool immediately, Health.AttackFlags flags, bool result, in DamageState state)
        {
            if (!state.Entered || !result || !immediately) return;
            if (state.EnemyHit)
            {
                EnemyHitEvent hit = new EnemyHitEvent
                {
                    Source = SourceOf(attacker),
                    Damage = Mathf.Max(0f, state.Hp - victim.HP),
                    HpAfter = victim.HP,
                    TotalHp = victim.totalHP,
                    Died = _victimDied,
                    X = location.x,
                    Y = location.y,
                    Z = location.z,
                    AttackType = (int)type,
                    AttackFlags = (int)flags,
                    EnemiesLeft = (ushort)Mathf.Min(state.EnemiesLeft, ushort.MaxValue)
                };
                CopyRandom(state.Random, ref hit);
                Encounter.SendHit(victim, hit);
            }
            else if (state.PropHit)
            {
                PlayerFarming by = PlayerOf(attacker);
                bool own = by != null && by == Local;
                if (Encounter.IsWeapon(victim))
                {
                    if (own && !_applyingPartnerHit) SendHazardStruck(victim, damage, location, type, flags);
                }
                else if (_victimDied && (own || (_session.IsHost && by == null))) SendBroken(victim, own, location, type);
            }
        }

        internal void LeaveDamage(in DamageState state)
        {
            if (!state.Entered) return;
            state.Scope.Dispose();
            _victim = state.PreviousVictim;
            _victimDied = state.PreviousDied;
        }

        private static unsafe void CopyRandom(UnityEngine.Random.State state, ref EnemyHitEvent hit)
        {
            int* seed = (int*)&state;
            hit.Random0 = seed[0];
            hit.Random1 = seed[1];
            hit.Random2 = seed[2];
            hit.Random3 = seed[3];
        }

        private static unsafe UnityEngine.Random.State RandomOf(in EnemyHitEvent hit)
        {
            UnityEngine.Random.State state = default;
            int* seed = (int*)&state;
            seed[0] = hit.Random0;
            seed[1] = hit.Random1;
            seed[2] = hit.Random2;
            seed[3] = hit.Random3;
            return state;
        }

        // ---------------- DAMAGE TO PLAYERS ----------------

        private bool BeforePlayerDamage(Health victim, float damage, GameObject attacker, Vector3 location, Health.AttackTypes type,
            bool immediately, Health.AttackFlags flags, ref bool result, ref DamageState state)
        {
            PlayerFarming player = victim.playerFarming != null ? victim.playerFarming : victim.GetComponent<PlayerFarming>();
            if (player == null || !Plugin.Runtime.RemotePlayers.IsRemotePlayer(player))
            {
                Enter(victim, ref state);
                return true;
            }
            // The partner's own machine has the same hitboxes and bullets and decides. Only blows an enemy brain deals
            // by measuring a distance, and objects that are mere pictures over there, have to be reported.
            if (_session.IsHost && (EncounterContext.BrainRunning || Encounter.Mirror.IsOnlyShown(attacker)))
                SendDirectHit(player, damage, attacker, location, type, immediately, flags);
            result = false;
            return false;
        }

        private void SendDirectHit(PlayerFarming target, float damage, GameObject attacker, Vector3 location, Health.AttackTypes type,
            bool immediately, Health.AttackFlags flags)
        {
            if (!Encounter.PartnerListening) return;
            bool placed = attacker != null && attacker != target.gameObject;
            Vector3 centre = placed ? attacker.transform.position : location;
            NetWriter w = Encounter.Begin(EncounterMessage.DirectHit, 72);
            Encounter.Values.WriteReference(w, placed ? attacker : null);
            EncounterValues.Write(w, location);
            w.WriteSingle(Vector2.Distance(centre, target.transform.position));
            w.WriteSingle(damage);
            w.WriteInt32((int)type);
            w.WriteBool(immediately);
            w.WriteInt32((int)flags);
            Encounter.Send(w);
        }

        private void ReceiveDirectHit(NetReader r)
        {
            GameObject attacker = (GameObject)Encounter.Values.ReadReference(r, typeof(GameObject));
            Vector3 location = EncounterValues.ReadVector3(r);
            float reach = r.ReadSingle();
            float damage = r.ReadSingle();
            Health.AttackTypes type = (Health.AttackTypes)r.ReadInt32();
            bool immediately = r.ReadBool();
            Health.AttackFlags flags = (Health.AttackFlags)r.ReadInt32();
            PlayerFarming local = Local;
            if (local == null || local.IsKnockedOut) return;
            // This player may have left the danger zone before the host's picture of them did.
            Vector3 centre = attacker != null ? attacker.transform.position : location;
            if (Vector2.Distance(centre, local.transform.position) > reach + HitTolerance) return;
            local.health.DealDamage(damage, attacker != null ? attacker : local.gameObject, location, BreakBlocking: false, type, immediately, flags);
        }

        // ---------------- CLIENT HITS ENEMIES ----------------

        private void Claim(Health victim, float damage, GameObject attacker, Vector3 location, Health.AttackTypes type, Health.AttackFlags flags)
        {
            uint room = Encounter.Room;
            PlayerFarming local = Local;
            if (room == 0 || local == null || local.IsKnockedOut || !Encounter.TryGetId(victim, out int id)) return;

            // Visible at once; the confirmed hit follows with all native effects.
            victim.GetComponentInChildren<SimpleSpineFlash>()?.FlashFillRed();

            // The host sees only the avatar as attacker, so what the native code reads from the blade is decided here.
            if (type == Health.AttackTypes.Projectile && attacker != null && attacker.GetComponentInParent<MegaSlash>() != null)
            {
                CurseData curse = EquipmentManager.GetCurseData(local.currentCurse);
                if (local.currentCurse == EquipmentType.MegaSlash_Ice && UnityEngine.Random.value <= curse.Chance) flags |= Health.AttackFlags.Ice;
                else if (local.currentCurse == EquipmentType.MegaSlash_Charm && UnityEngine.Random.value <= curse.Chance) flags |= Health.AttackFlags.Charm;
            }

            _sendToHostOrBroadcast(new EnemyHitClaimPacket
            {
                PlayerId = _session.LocalPlayerId,
                Room = room,
                NetEnemyId = id,
                Damage = damage,
                AttackType = (int)type,
                AttackFlags = (int)flags,
                Ranged = attacker != local.gameObject || (type != Health.AttackTypes.Melee && type != Health.AttackTypes.Heavy),
                HitX = location.x,
                HitY = location.y,
                HitZ = location.z
            }.Serialize(), DeliveryMode.ReliableOrdered);
        }

        public void HostHandleEnemyHitClaim(int peerId, NetReader r)
        {
            EnemyHitClaimPacket claim = EnemyHitClaimPacket.Deserialize(r);
            if (!_session.IsHost || !_session.TryGetRemoteByPeer(peerId, out RemotePlayerInfo peer) || peer.PlayerId != claim.PlayerId) return;
            PlayerFarming partner = Partner;
            if (partner == null || !partner.gameObject.activeInHierarchy || partner.IsKnockedOut) return;

            bool alive = Encounter.TryGetHealth(claim.NetEnemyId, out Health victim) && victim.gameObject.activeInHierarchy &&
                victim.HP > 0f && !Encounter.Credits.IsDead(claim.NetEnemyId);
            HitValidationResult verdict = Validator.ValidateHitClaim(claim.PlayerId, claim.Room, Encounter.Room, alive,
                alive && (victim.invincible || victim.untouchable || !victim.enabled), claim.Damage,
                alive ? Vector2.Distance(partner.transform.position, victim.transform.position) : 0f,
                claim.Ranged, Time.unscaledTime, out float damage);
            if (verdict != HitValidationResult.Valid) return;

            Health.AttackTypes type = (Health.AttackTypes)claim.AttackType;
            // Two swings at the same moment are a native co-op critical.
            if (type == Health.AttackTypes.Melee && partner.playerWeapon != null) SetTimeOfAttack(partner.playerWeapon, Time.time);
            bool before = _applyingPartnerHit;
            _applyingPartnerHit = true;
            try
            {
                victim.DealDamage(damage, partner.gameObject, new Vector3(claim.HitX, claim.HitY, claim.HitZ), BreakBlocking: false, type,
                    dealDamageImmediately: true, (Health.AttackFlags)claim.AttackFlags);
            }
            finally
            {
                _applyingPartnerHit = before;
            }
        }

        // ---------------- CLIENT REPEATS THE HOST'S HITS ----------------

        public void ClientHandleEnemyHealthEvent(NetReader r)
        {
            EnemyHitEvent hit = EnemyHitEvent.Deserialize(r);
            if (!_session.IsClient) return;
            switch (Encounter.AcceptHit(hit, out Health victim))
            {
                case HitDecision.Damage:
                    Repeat(victim, hit);
                    Encounter.AfterRepeatedHit(victim, hit.HpAfter);
                    break;
                case HitDecision.Kill:
                    // Kill counters, unlocks and boss progress were written by the host already.
                    using (Plugin.Runtime.CultState.Quiet()) RepeatDeath(victim, hit);
                    break;
            }
        }

        private void RepeatDeath(Health victim, in EnemyHitEvent hit)
        {
            // Native boss code asks how many enemies are left.
            List<Health> hidden = null;
            for (int i = Health.team2.Count - 1; i >= 0 && Health.team2.Count > hit.EnemiesLeft; i--)
            {
                if (Health.team2[i] == victim) continue;
                (hidden ??= new List<Health>()).Add(Health.team2[i]);
                Health.team2.RemoveAt(i);
            }
            bool died;
            try
            {
                died = Repeat(victim, hit);
            }
            catch (Exception e)
            {
                // The body stays until the host's is gone; EncounterSyncService clears it away then.
                _log.Error($"[COMBAT] The native death of {victim?.name} failed: {e}");
                died = true;
            }
            if (hidden != null)
                foreach (Health other in hidden)
                    if (other != null && other.isActiveAndEnabled && other.team == Health.Team.Team2 && !Health.team2.Contains(other)) Health.team2.Add(other);
            if (died || victim == null) return;
            _log.Warn($"[COMBAT] {victim.name} did not die natively; removing it.");
            ObjectPool.Recycle(victim.gameObject);
        }

        private bool Repeat(Health victim, in EnemyHitEvent hit)
        {
            GameObject attacker = null;
            if (hit.Source == HitSource.Host || hit.Source == HitSource.Client)
                foreach (PlayerFarming player in PlayerFarming.players)
                    if (player != null && player.isLamb == (hit.Source == HitSource.Host)) attacker = player.gameObject;
            if (attacker == null && hit.Source != HitSource.Nobody) attacker = victim.gameObject;

            // The host has applied armour, weaknesses and shields to this number.
            float modifier = victim.DamageModifier, arrows = victim.ArrowAttackVulnerability, melee = victim.MeleeAttackVulnerability;
            bool immune = victim.ImmuneToPlayer;
            victim.DamageModifier = victim.ArrowAttackVulnerability = victim.MeleeAttackVulnerability = 1f;
            victim.ImmuneToPlayer = false;
            float native = victim.HasShield ? 0.2f : 1f;
            if (victim.protector != null) native *= victim.protector.damageMultiplier;
            if (native <= 0f) native = 1f;

            victim.damageEventQueue = null;
            victim.totalHP = hit.TotalHp;
            victim.HP = hit.Died ? Mathf.Max(hit.Damage, 1f) : hit.HpAfter + hit.Damage;
            float damage = (hit.Died ? victim.CurrentHP + 1f : hit.Damage) / native;
            if (!victim.enabled) victim.enabled = true;
            victim.invincible = victim.untouchable = false;
            if (victim.state != null && victim.state.CURRENT_STATE == StateMachine.State.InActive)
                victim.state.CURRENT_STATE = StateMachine.State.Idle;

            // Ailments arrive with the vitals.
            const Health.AttackFlags separate = Health.AttackFlags.NonLethal | Health.AttackFlags.Poison | Health.AttackFlags.Ice |
                Health.AttackFlags.Charm | Health.AttackFlags.Electrified | Health.AttackFlags.Burn;
            Health.AttackFlags flags = (Health.AttackFlags)hit.AttackFlags & ~separate;
            // A replay must never start death callbacks for a survivor. Native NonLethal
            // leaves 0.1 HP; AfterRepeatedHit restores the host's exact HP immediately.
            if (!hit.Died && hit.Damage > 0f && hit.HpAfter <= 0.1f)
                flags |= Health.AttackFlags.NonLethal;
            float dealt = DataManager.Instance.PlayerDamageDealt, dealtThisRun = DataManager.Instance.PlayerDamageDealtThisRun;

            Health previousVictim = _victim, previousRepeat = _repeatVictim;
            bool previousDied = _victimDied, previousRepeating = _repeating;
            UnityEngine.Random.State random = UnityEngine.Random.state;
            _victim = _repeatVictim = victim;
            _victimDied = false;
            _repeating = true;
            try
            {
                UnityEngine.Random.state = RandomOf(hit);
                using (EncounterContext.Apply())
                    victim.DealDamage(damage, attacker, new Vector3(hit.X, hit.Y, hit.Z), BreakBlocking: true, (Health.AttackTypes)hit.AttackType,
                        dealDamageImmediately: true, flags);
                return _victimDied;
            }
            finally
            {
                UnityEngine.Random.state = random;
                DataManager.Instance.PlayerDamageDealt = dealt;
                DataManager.Instance.PlayerDamageDealtThisRun = dealtThisRun;
                _victim = previousVictim;
                _victimDied = previousDied;
                _repeatVictim = previousRepeat;
                _repeating = previousRepeating;
                if (victim != null)
                {
                    victim.DamageModifier = modifier;
                    victim.ArrowAttackVulnerability = arrows;
                    victim.MeleeAttackVulnerability = melee;
                    victim.ImmuneToPlayer = immune;
                }
            }
        }

        // ---------------- AILMENTS ----------------

        // Client: poison, ice and the like on an enemy are the host's to give.
        internal bool BeforeAilment(Health victim, EnemyAilments ailment, float duration)
        {
            if (!_session.IsClient || victim.isPlayer || !Encounter.IsPuppet(victim)) return true;
            if (_repeating) return false;
            if (EncounterContext.Applying) return true;
            if (Encounter.Room == 0 || !Encounter.TryGetId(victim, out int id)) return false;
            NetWriter w = Encounter.Begin(EncounterMessage.StatusClaim, 24);
            w.WriteInt32(id);
            w.WriteByte((byte)ailment);
            w.WriteSingle(duration);
            Encounter.Send(w);
            return false;
        }

        private void ReceiveAilment(NetReader r)
        {
            int id = r.ReadInt32();
            EnemyAilments ailment = (EnemyAilments)r.ReadByte();
            float duration = r.ReadSingle();
            PlayerFarming partner = Partner;
            if (partner == null || partner.IsKnockedOut || !Encounter.TryGetHealth(id, out Health victim) || victim.HP <= 0f) return;
            duration = duration > 0f ? Mathf.Min(duration, 30f) : -1f;
            switch (ailment)
            {
                case EnemyAilments.Poison: victim.AddPoison(partner.gameObject, duration); break;
                case EnemyAilments.Burn: victim.AddBurn(partner.gameObject, duration); break;
                case EnemyAilments.Ice: victim.AddIce(duration); break;
                case EnemyAilments.Charm: victim.AddCharm(); break;
                case EnemyAilments.Electrified: victim.AddElectrified(partner.gameObject); break;
                case EnemyAilments.Frozen: victim.AddFreezeTime(duration); break;
            }
        }

        // Client: ticks, durations and queued hits of enemies run on the host.
        internal bool BeforeHealthUpdate(Health health)
        {
            if (_session.IsClient && !health.isPlayer && Encounter.IsPuppet(health)) return false;
            _updating = health;
            return true;
        }

        internal void AfterHealthUpdate() => _updating = null;

        // ---------------- PARRIED BULLETS, KICKED BOMBS, BROKEN POTS ----------------

        private void SendHazardStruck(Health hazard, float damage, Vector3 location, Health.AttackTypes type, Health.AttackFlags flags)
        {
            if (Encounter.Room == 0 || !Encounter.Mirror.TryFind(hazard.transform, out _, out _)) return;
            NetWriter w = Encounter.Begin(EncounterMessage.HazardStruck, 48);
            Encounter.Values.WriteReference(w, hazard);
            w.WriteSingle(damage);
            EncounterValues.Write(w, location);
            w.WriteInt32((int)type);
            w.WriteInt32((int)flags);
            Encounter.Send(w);
        }

        private void ReceiveHazardStruck(NetReader r)
        {
            Health hazard = (Health)Encounter.Values.ReadReference(r, typeof(Health));
            float damage = r.ReadSingle();
            Vector3 location = EncounterValues.ReadVector3(r);
            Health.AttackTypes type = (Health.AttackTypes)r.ReadInt32();
            Health.AttackFlags flags = (Health.AttackFlags)r.ReadInt32();
            PlayerFarming partner = Partner;
            if (hazard == null || partner == null || hazard.team == Health.Team.PlayerTeam) return;
            ApplyPartnerHit(() => hazard.DealDamage(Mathf.Clamp(damage, 0f, CombatValidator.MaxPlausibleSingleHitDamage), partner.gameObject, location,
                BreakBlocking: false, type, dealDamageImmediately: true, flags));
        }

        private void SendBroken(Health prop, bool own, Vector3 location, Health.AttackTypes type)
        {
            if (Encounter.Room == 0 && EncounterSyncService.InDungeon) return;
            NetWriter w = Encounter.Begin(EncounterMessage.BreakableBroken, 96);
            w.WriteString(EncounterValues.PathOf(prop.transform));
            w.WriteString(EncounterValues.PlainName(prop.name));
            EncounterValues.Write(w, prop.transform.position);
            w.WriteBool(own);
            EncounterValues.Write(w, location);
            w.WriteInt32((int)type);
            Encounter.Send(w);
        }

        private void ReceiveBroken(NetReader r)
        {
            string path = r.ReadString();
            string name = r.ReadString();
            Vector3 position = EncounterValues.ReadVector3(r);
            bool byPartner = r.ReadBool();
            Vector3 location = EncounterValues.ReadVector3(r);
            Health.AttackTypes type = (Health.AttackTypes)r.ReadInt32();
            // Breaking things shifts the order of siblings, so the place decides before the path does.
            Health prop = null;
            float best = 0.5f;
            foreach (Health candidate in Health.neutralTeam)
            {
                if (candidate == null || EncounterValues.PlainName(candidate.name) != name) continue;
                float distance = Vector2.Distance(candidate.transform.position, position);
                if (distance >= best) continue;
                best = distance;
                prop = candidate;
            }
            if (prop == null) prop = EncounterValues.FindPath(path)?.GetComponent<Health>();
            if (prop == null && EncounterSyncService.InDungeon) Plugin.Runtime.Broken.NotHere(name, position);
            if (prop == null || prop.team != Health.Team.Neutral || prop.HP <= 0f) return;
            GameObject attacker = byPartner && Partner != null ? Partner.gameObject : prop.gameObject;
            ApplyPartnerHit(() => prop.DealDamage(prop.CurrentHP + 1f, attacker, location, BreakBlocking: true, type, dealDamageImmediately: true));
        }

        /// <summary>As if the partner had broken it, whose game has given out what was in it.</summary>
        internal void BreakForPartner(Health prop)
        {
            if (Partner == null) return;
            ApplyPartnerHit(() => prop.DealDamage(prop.CurrentHP + 1f, Partner.gameObject, prop.transform.position, BreakBlocking: true, dealDamageImmediately: true));
        }

        private void ApplyPartnerHit(Action hit)
        {
            bool before = _applyingPartnerHit;
            _applyingPartnerHit = true;
            try { hit(); }
            finally { _applyingPartnerHit = before; }
        }

        // ---------------- CURSES ----------------

        // The partner's avatar casts the same curse. Its projectiles look and fly like the real ones and hurt nobody.
        internal void OnCurseCast(PlayerSpells spells, float charge, bool smallScale, bool fromFamiliar)
        {
            if (!Connected || smallScale || fromFamiliar || spells.playerFarming != Local || Encounter.Room == 0) return;
            NetWriter w = Encounter.Begin(EncounterMessage.CurseCast, 32);
            w.WriteInt32((int)spells.playerFarming.currentCurse);
            w.WriteSingle(spells.AimAngle);
            w.WriteSingle(charge);
            // Native reach of an aimed curse.
            bool mouse = spells.playerFarming.canUseKeyboard && InputManager.General.MouseInputActive;
            Vector3 target = mouse ? MouseTarget(spells, 6f) - spells.transform.position : SpellTarget(spells);
            EncounterValues.Write(w, target);
            Encounter.Send(w);
            CurseDice.Mark(spells, spells.AimAngle, target);
        }

        private void ReceiveCurse(NetReader r)
        {
            EquipmentType curse = (EquipmentType)r.ReadInt32();
            float angle = r.ReadSingle(), charge = r.ReadSingle();
            Vector3 target = EncounterValues.ReadVector3(r);
            PlayerFarming partner = Partner;
            if (partner == null || partner.playerSpells == null || partner.currentCurse != curse || !partner.gameObject.activeInHierarchy) return;
            CurseData data = EquipmentManager.GetCurseData(curse);
            if (data == null) return;
            PlayerSpells spells = partner.playerSpells;
            bool invincible = partner.health.invincible, untouchable = partner.health.untouchable;
            partner.state.facingAngle = partner.state.LookAngle = angle;
            spells.AimAngle = angle;
            SpellAim(spells) = null;
            SpellCharge(spells) = charge;
            SpellTarget(spells) = target;
            using (EncounterContext.Unmirrored())
            {
                switch (data.PrimaryEquipmentType)
                {
                    case EquipmentType.Tentacles: spells.Spell_Tentacle(shooter: partner.gameObject); break;
                    case EquipmentType.EnemyBlast: spells.Spell_EnemyBlast(shooter: partner.gameObject); break;
                    case EquipmentType.ProjectileAOE:
                        spells.Spell_ProjectileAOE(shooter: partner.gameObject);
                        CurseDice.Mark(spells, angle, target);
                        break;
                    case EquipmentType.MegaSlash: spells.Spell_MegaSlash(shooter: partner.gameObject); break;
                    case EquipmentType.Fireball: spells.Spell_Fireball(curse, shooter: partner.gameObject); break;
                    case EquipmentType.Barrier: spells.Spell_Barrier(curse, false, partner.gameObject, 1f, angle); break;
                    // Teleport: the avatar's position and animation already show it.
                }
            }
            SpellAim(spells) = null;
            // Some curses protect the caster. The partner's state packets carry the real protection.
            partner.health.invincible = invincible;
            partner.health.untouchable = untouchable;
        }

        // ---------------- BLUNDERBUSS ----------------

        private static readonly System.Reflection.MethodInfo Shoot = AccessTools.Method(typeof(PlayerWeapon), "DoBlunderbussAttack");

        /// <summary>For the trial.</summary>
        internal int ShotsShown { get; private set; }

        // Bullets left before the shot, or -1 for a gun that has not been used yet and loads itself.
        internal static float BulletsOf(PlayerFarming player) =>
            Gun(player) is BlunderAmmo gun && gun != null && gun.gameObject.activeSelf ? gun.blunderAmmo : -1f;

        private static BlunderAmmo Gun(PlayerFarming player) => player != null && player.playerWeapon != null ? player.playerWeapon.blunderAmmo : null;

        // The muzzle flash, the bullets above the head and the click of an empty gun come from the attack itself, not from its animation.
        internal void OnShot(PlayerFarming player, float bullets, float power, Vector3 scale, Health.AttackTypes type, bool heavy)
        {
            if (!Connected || player != Local || Encounter.Room == 0) return;
            NetWriter w = Encounter.Begin(EncounterMessage.GunShot, 48);
            w.WriteSingle(player.state.facingAngle);
            w.WriteSingle(bullets);
            w.WriteSingle(power);
            EncounterValues.Write(w, scale);
            w.WriteInt32((int)type);
            w.WriteBool(heavy);
            Encounter.Send(w);
        }

        private void ReceiveShot(NetReader r)
        {
            float angle = r.ReadSingle(), bullets = r.ReadSingle(), power = r.ReadSingle();
            Vector3 scale = EncounterValues.ReadVector3(r);
            var type = (Health.AttackTypes)r.ReadInt32();
            bool heavy = r.ReadBool();
            PlayerFarming partner = Partner;
            if (partner == null || !partner.gameObject.activeInHierarchy || partner.IsKnockedOut || Gun(partner) == null) return;
            WeaponData gun = EquipmentManager.GetWeaponData(partner.currentWeapon);
            if (gun == null || gun.PrimaryEquipmentType != EquipmentType.Blunderbuss) return;
            partner.state.facingAngle = partner.state.LookAngle = angle;
            Gun(partner).Init(partner);
            if (bullets >= 0f) Gun(partner).blunderAmmo = bullets;
            using (EncounterContext.Unmirrored()) Shoot.Invoke(partner.playerWeapon, new object[] { power, scale, type, heavy });
            ShotsShown++;
        }

        // ---------------- ENCOUNTER MESSAGES ----------------

        internal bool HandleEncounter(EncounterMessage kind, uint room, NetReader r)
        {
            switch (kind)
            {
                case EncounterMessage.RunOver:
                    ReceiveRunOver();
                    return true;
                case EncounterMessage.RunRecovered:
                    ReceiveRecovery(r);
                    return true;
                case EncounterMessage.FleeceBonus:
                    FleeceBonus.Receive(r.ReadSingle());
                    return true;
                case EncounterMessage.FleeceLost:
                    PlayerFleeceManager.ResetDamageModifier();
                    return true;
                case EncounterMessage.DeathMusic:
                    _musicDue = true;
                    PlayDeathMusic();
                    return true;
                case EncounterMessage.ReviveRefused:
                    // The hearts were paid on this machine before the host could answer.
                    Local?.health.Heal(Mathf.Clamp(r.ReadSingle(), 0f, 4f));
                    _showToast?.Invoke("Too late to revive your partner.");
                    return true;
            }
            bool current = room != 0 && room == Encounter.Room;
            switch (kind)
            {
                case EncounterMessage.DirectHit:
                    if (current) ReceiveDirectHit(r);
                    return true;
                case EncounterMessage.StatusClaim:
                    if (current) ReceiveAilment(r);
                    return true;
                case EncounterMessage.HazardStruck:
                    if (current) ReceiveHazardStruck(r);
                    return true;
                case EncounterMessage.BreakableBroken:
                    if (current || room == 0 && Encounter.Room == 0 && !EncounterSyncService.InDungeon && Partner != null && Partner.gameObject.activeInHierarchy) ReceiveBroken(r);
                    return true;
                case EncounterMessage.BrokenProps:
                    if (current) Plugin.Runtime.Broken.Receive(r);
                    return true;
                case EncounterMessage.CurseCast:
                    if (current) ReceiveCurse(r);
                    return true;
                case EncounterMessage.StompHead:
                    if (current) StompHeads.Receive(r);
                    return true;
                case EncounterMessage.GunShot:
                    if (current) ReceiveShot(r);
                    return true;
                default:
                    return false;
            }
        }

        // ---------------- PACKETS OWNED BY THE ENCOUNTER ----------------

        public void HostBroadcastEnemies() => Encounter.SendMotion();

        public void ClientApplyEnemyBatch(NetReader r)
        {
            if (_session.IsClient) Encounter.ApplyMotion(r);
        }

        public void ClientHandleProjectileSpawn(NetReader r)
        {
            if (_session.IsClient) Encounter.HandleMirror(r);
        }

        // Every frame on both machines.
        public void ClientTickEnemyInterpolation(float deltaTime)
        {
            Encounter.Interpolate(deltaTime);
            TickRunOver();
        }

        // ---------------- HEARTS ----------------

        public void BroadcastLocalCombatState()
        {
            if (!Connected) return;
            PlayerFarming local = Local;
            if (local == null || local.health == null) return;
            _sendToHostOrBroadcast(new PlayerCombatStatePacket
            {
                PlayerId = _session.LocalPlayerId,
                Hp = local.health.HP,
                TotalHp = local.health.totalHP,
                BlueHearts = local.health.BlueHearts,
                BlackHearts = local.health.BlackHearts,
                SpiritHearts = local.health.SpiritHearts,
                FireHearts = local.health.FireHearts,
                IceHearts = local.health.IceHearts,
                Fervour = local.playerSpells?.faithAmmo != null ? local.playerSpells.faithAmmo.Ammo : 0f,
                IsKnockedOut = local.IsKnockedOut,
                Invincible = local.health.invincible,
                Untouchable = local.health.untouchable
            }.Serialize(), DeliveryMode.UnreliableSequenced);
        }

        public void ApplyRemoteCombatState(NetReader r)
        {
            PlayerCombatStatePacket pkt = PlayerCombatStatePacket.Deserialize(r);
            if (pkt.PlayerId == _session.LocalPlayerId) return;
            PlayerFarming partner = Partner;
            if (partner == null || partner.health == null || MMTransition.IsPlaying || Time.unscaledTime < _ignorePartnerStateUntil) return;

            // Wake checks the old HP before clearing invincibility and the downed animations.
            if (!pkt.IsKnockedOut && partner.IsKnockedOut && !_runOver)
            {
                if (_session.IsHost) _arbiter.Rise(PartnerId);
                ApplyRemoteKnockout(partner, knockedOut: false);
            }

            partner.health.totalHP = pkt.TotalHp;
            partner.health.HP = pkt.Hp;
            partner.health.BlueHearts = pkt.BlueHearts;
            partner.health.BlackHearts = pkt.BlackHearts;
            if (partner.health.TotalSpiritHearts < pkt.SpiritHearts) partner.health.TotalSpiritHearts = pkt.SpiritHearts;
            partner.health.SpiritHearts = pkt.SpiritHearts;
            partner.health.FireHearts = pkt.FireHearts;
            partner.health.IceHearts = pkt.IceHearts;
            // The host's enemies pick their targets by these.
            partner.health.invincible = pkt.Invincible;
            partner.health.untouchable = pkt.Untouchable;
            if (partner.playerSpells?.faithAmmo != null) partner.playerSpells.faithAmmo.Ammo = pkt.Fervour;

            if (pkt.IsKnockedOut && !partner.IsKnockedOut) ApplyRemoteKnockout(partner, knockedOut: true);
        }

        // ---------------- KNOCKOUT ----------------

        private static bool HasTheDeal(PlayerFarming player) =>
            TrinketManager.HasTrinket(TarotCards.Card.TheDeal, player) && !TrinketManager.IsOnCooldown(TarotCards.Card.TheDeal, player);

        // Around PlayerController.OnDie. Vanilla ends the run when the last one falls, but both may fall at the same time on
        // two machines. The client therefore always goes down like the first one, and the host decides what it means.
        // Returns the partner's flag to restore afterwards.
        internal bool? BeforePlayerDeath(PlayerFarming player)
        {
            if (!Connected || player == null || player != Local) return null;
            PlayerFarming partner = Partner;
            if (partner == null) return null;
            bool partnerDown = partner.IsKnockedOut;
            if (_session.IsHost)
            {
                if (!_runOver) partner.IsKnockedOut = _arbiter.IsDown(PartnerId);
            }
            else if (partnerDown && !HasTheDeal(player)) partner.IsKnockedOut = false;
            return partnerDown;
        }

        internal void AfterPlayerDeath(PlayerFarming player, bool? partnerDown)
        {
            if (!partnerDown.HasValue) return;
            if (Partner != null) Partner.IsKnockedOut = partnerDown.Value || (_session.IsHost && _arbiter.IsDown(PartnerId));
            if (!_session.IsHost || _runOver) return;
            if (_arbiter.Fall(_session.LocalPlayerId, HasTheDeal(player)) == FallOutcome.RunOver)
            {
                _runOverPlayed = true;
                BeginRunOver();
            }
        }

        public void OnLocalPlayerKnockedOut(PlayerFarming pf)
        {
            if (IsApplyingKnockoutFromNet || !Connected || pf != Local) return;
            _localDownAt = Time.unscaledTime;
            // However this fall came about, the partner may help. If the partner is down too, AfterPlayerDeath decides.
            if (_session.IsHost && !_arbiter.IsDown(PartnerId)) _arbiter.Fall(_session.LocalPlayerId, canReviveSelf: false);
            _sendToHostOrBroadcast(CombatPacketBuilder.BuildPlayerKnockout(_session.LocalPlayerId, knockedOut: true), DeliveryMode.ReliableOrdered);
            _showToast?.Invoke("Your partner can revive you.");
        }

        public void HandlePlayerKnockoutEvent(NetReader r)
        {
            byte playerId = r.ReadByte();
            bool knockedOut = r.ReadBool();
            PlayerFarming partner = Partner;
            if (playerId != PartnerId || partner == null) return;
            FallOutcome outcome = _session.IsHost && knockedOut ? _arbiter.Fall(playerId, canReviveSelf: false) : FallOutcome.Down;
            _ignorePartnerStateUntil = Time.unscaledTime + StateGrace;
            ApplyRemoteKnockout(partner, knockedOut);
            if (outcome == FallOutcome.RunOver) BeginRunOver();
            else if (knockedOut)
            {
                string name = _session.TryGetRemoteById(playerId, out RemotePlayerInfo info) ? info.Name : "Partner";
                _showToast?.Invoke($"{name} is down. Revive them or clear the room.");
            }
        }

        private void ApplyRemoteKnockout(PlayerFarming target, bool knockedOut)
        {
            IsApplyingKnockoutFromNet = true;
            try
            {
                if (knockedOut) CoopManager.KnockOutPlayer(target);
                else CoopManager.WakeKnockedOutPlayer(target, wakeUpHealth: 2f, pauseTime: false);
            }
            finally
            {
                IsApplyingKnockoutFromNet = false;
            }
        }

        // ---------------- REVIVE ----------------

        // Once both are down nothing local may stand anybody up again, until the host's native end of the run has begun.
        internal bool BeforeWake() => !_runOver || IsApplyingReviveFromNet || (_session.IsHost && _runOverPlayed);

        // The native wake happened. `reviver` paid for it with hearts, or is null when the room or a pick-up did it.
        internal void AfterWake(PlayerFarming target, PlayerFarming reviver, float wakeUpHealth)
        {
            if (!Connected || IsApplyingReviveFromNet || IsApplyingKnockoutFromNet || target == null) return;
            bool targetIsPartner = target != Local;
            if (targetIsPartner) _ignorePartnerStateUntil = Time.unscaledTime + StateGrace;
            if (_session.IsHost)
            {
                if (_runOver) return;
                byte targetId = targetIsPartner ? PartnerId : _session.LocalPlayerId;
                if (reviver != null) _arbiter.Revive(_session.LocalPlayerId, targetId);
                else _arbiter.Rise(targetId);
                // Host-only boss code wakes both players; the partner is woken on their own machine.
                if (targetIsPartner)
                    _sendToHostOrBroadcast(CombatPacketBuilder.BuildPlayerReviveCommit(reviver != null ? _session.LocalPlayerId : targetId, targetId,
                        wakeUpHealth > 0f ? wakeUpHealth : 2f), DeliveryMode.ReliableOrdered);
            }
            else if (targetIsPartner && reviver != null && reviver == Local)
            {
                _sendToHostOrBroadcast(CombatPacketBuilder.BuildPlayerReviveRequest(_session.LocalPlayerId, PartnerId, wakeUpHealth), DeliveryMode.ReliableOrdered);
            }
        }

        public void HostHandleReviveRequest(NetReader r)
        {
            byte reviverId = r.ReadByte();
            byte targetId = r.ReadByte();
            float wakeUpHealth = r.ReadSingle();
            if (!_session.IsHost || targetId != _session.LocalPlayerId || reviverId != PartnerId) return;
            PlayerFarming target = Local, reviver = Partner;
            Interaction_CoopRevive interaction = target != null ? target.GetComponent<Interaction_CoopRevive>() : null;
            bool valid = target != null && target.IsKnockedOut && reviver != null && !reviver.IsKnockedOut && reviver.gameObject.activeInHierarchy &&
                interaction != null && wakeUpHealth == interaction.reviveCost &&
                Vector3.Distance(target.transform.position, reviver.transform.position) <= Mathf.Max(3f, interaction.ActivateDistance) + 1f;
            if (!valid || !_arbiter.Revive(reviverId, targetId))
            {
                NetWriter w = Encounter.Begin(EncounterMessage.ReviveRefused, 16);
                w.WriteSingle(interaction != null ? interaction.reviveCost : 0f);
                Encounter.Send(w);
                return;
            }
            _sendToHostOrBroadcast(CombatPacketBuilder.BuildPlayerReviveCommit(reviverId, targetId, wakeUpHealth), DeliveryMode.ReliableOrdered);
            ApplyReviveCommit(reviverId, targetId, wakeUpHealth);
        }

        public void HandleReviveCommit(NetReader r) => ApplyReviveCommit(r.ReadByte(), r.ReadByte(), r.ReadSingle());

        private void ApplyReviveCommit(byte reviverId, byte targetId, float wakeUpHealth)
        {
            PlayerFarming target = targetId == _session.LocalPlayerId ? Local : Partner;
            // Nobody paid when a player got up by themselves.
            PlayerFarming reviver = reviverId == targetId ? null : reviverId == _session.LocalPlayerId ? Local : Partner;
            if (target == null || !target.IsKnockedOut || _runOver) return;
            Wake(target, reviver, wakeUpHealth);
        }

        private void Wake(PlayerFarming target, PlayerFarming reviver, float health)
        {
            IsApplyingReviveFromNet = true;
            try
            {
                CoopManager.WakeKnockedOutPlayer(target, health, reviver, Interaction_HeartPickupBase.HeartPickupType.Red, pauseTime: false);
            }
            finally
            {
                IsApplyingReviveFromNet = false;
            }
        }

        // ---------------- BOTH DOWN ----------------

        internal bool BothFell => _runOver;

        private const string DeathMusic = "event:/music/game_over/game_over";

        // Part of the native death, which only the host plays. Not heard when The Deal brings the Lamb back.
        internal void OnMusic(string path)
        {
            if (path == DeathMusic && _session.IsHost && Connected) Encounter.Send(Encounter.Begin(EncounterMessage.DeathMusic, 8));
        }

        // The host's death may begin a moment before the host says that both are down.
        private bool _musicDue;

        private void PlayDeathMusic()
        {
            if (!_musicDue || !_runOver) return;
            _musicDue = false;
            AudioManager.Instance.PlayMusic(DeathMusic);
        }

        internal void SendFleeceBonus(float bonus)
        {
            NetWriter w = Encounter.Begin(EncounterMessage.FleeceBonus, 16);
            w.WriteSingle(bonus);
            Encounter.Send(w);
        }

        internal void SendFleeceLost() => Encounter.Send(Encounter.Begin(EncounterMessage.FleeceLost, 8));

        // The Lamb stands out from the grey picture, as on the host's screen.
        private PlayerFarming _greyLamb;

        private void ShowGreyLamb(bool grey)
        {
            PlayerFarming lamb = grey ? Partner : _greyLamb;
            _greyLamb = grey ? lamb : null;
            if (lamb == null || lamb.Spine == null) return;
            lamb.Spine.CustomMaterialOverride.Clear();
            if (grey) lamb.Spine.CustomMaterialOverride.Add(lamb.originalMaterial, lamb.BW_Material);
        }

        // The host plays vanilla's end: The Deal, the sacrifice room or the death screen, which StorySyncService shares.
        private void BeginRunOver()
        {
            _runOver = true;
            _runOverAt = Mathf.Max(Time.unscaledTime, _localDownAt + KnockoutAnimation);
            Encounter.Send(Encounter.Begin(EncounterMessage.RunOver, 8));
            _log.Info("[COMBAT] Both players are down.");
        }

        private void ReceiveRunOver()
        {
            PlayerFarming local = Local;
            if (_runOver || local == null) return;
            _runOver = true;
            if (!local.IsKnockedOut)
            {
                IsApplyingKnockoutFromNet = true;
                try { CoopManager.KnockOutPlayer(local); }
                finally { IsApplyingKnockoutFromNet = false; }
            }
            HUD_Manager.Instance.ShowBW(1f, 0f, 1f);
            ShowGreyLamb(true);
            PlayDeathMusic();
        }

        private void TickRunOver()
        {
            FleeceBonus.Tick();
            if (!_session.IsActive || !EncounterSyncService.InDungeon)
            {
                if (_runOver || _arbiter.IsDown(ProtocolConstants.HostPlayerId) || _arbiter.IsDown(ProtocolConstants.FirstClientPlayerId)) ClearRunState();
                return;
            }
            PlayerFarming local = Local;
            if (!_runOver || !_session.IsHost || local == null || local.playerController == null) return;
            if (!_runOverPlayed)
            {
                if (Time.unscaledTime < _runOverAt) return;
                _runOverPlayed = true;
                // Already on the ground: the native death of the last player starts from there.
                local.GetComponent<Interaction_CoopRevive>().enabled = false;
                local.IsKnockedOut = false;
                if (Partner != null) Partner.IsKnockedOut = true;
                Die(local.playerController, local.gameObject, local.transform.position, local.health, Health.AttackTypes.Melee, (Health.AttackFlags)0);
                return;
            }
            bool elsewhere = RespawnRoomManager.Instance != null && RespawnRoomManager.Instance.gameObject.activeInHierarchy;
            if (elsewhere || MMTransition.IsPlaying || Encounter.Room == 0 || local.health.HP <= 0f || local.health.CurrentHP <= 0f ||
                IsFalling(local.state.CURRENT_STATE)) return;
            _runOver = _runOverPlayed = false;
            _arbiter.Clear();
            _ignorePartnerStateUntil = Time.unscaledTime + StateGrace;
            NetWriter w = Encounter.Begin(EncounterMessage.RunRecovered, 32);
            w.WriteSingle(Mathf.Max(local.health.HP, 1f));
            w.WriteSingle(local.health.SpiritHearts);
            w.WriteSingle(local.health.BlueHearts);
            w.WriteSingle(local.health.BlackHearts);
            w.WriteSingle(local.health.FireHearts);
            w.WriteSingle(local.health.IceHearts);
            Encounter.Send(w);
            if (Partner != null && Partner.IsKnockedOut) Wake(Partner, null, local.health.HP);
            _log.Info("[COMBAT] The run goes on.");
        }

        private static bool IsFalling(StateMachine.State state) => state == StateMachine.State.GameOver || state == StateMachine.State.FinalGameOver ||
            state == StateMachine.State.Dieing || state == StateMachine.State.Dead || state == StateMachine.State.Resurrecting ||
            state == StateMachine.State.Respawning || state == StateMachine.State.InActive;

        private void ReceiveRecovery(NetReader r)
        {
            float hp = r.ReadSingle(), spirit = r.ReadSingle(), blue = r.ReadSingle(), black = r.ReadSingle(), fire = r.ReadSingle(), ice = r.ReadSingle();
            PlayerFarming local = Local;
            if (!_runOver || local == null) return;
            HUD_Manager.Instance.ShowBW(0.5f, 1f, 0f);
            ShowGreyLamb(false);
            if (local.IsKnockedOut) Wake(local, null, hp);
            _runOver = false;
            // As RespawnRoomManager does on the host.
            MMBiomeGeneration.BiomeGenerator biome = MMBiomeGeneration.BiomeGenerator.Instance;
            if (biome != null)
            {
                AudioManager.Instance.PlayMusic(biome.biomeMusicPath);
                if (biome.CurrentRoom?.generateRoom != null) AudioManager.Instance.SetMusicRoomID(biome.CurrentRoom.generateRoom.roomMusicID);
            }
            // Vanilla gives both players the hearts of the sacrifice.
            local.health.HP = hp;
            local.health.SpiritHearts = spirit;
            local.health.BlueHearts = blue;
            local.health.BlackHearts = black;
            local.health.FireHearts = fire;
            local.health.IceHearts = ice;
        }
    }
}
