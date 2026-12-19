using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    internal sealed partial class BattleNetwork
    {
        // Stage 10. Read all available boundaries before applying intervals, so a start and end received
        // together catch up only the owner's actual firing time. No attacker object is needed here.
        internal void AccumulateRemoteDamage()
        {
            var count = 0;
            while (count < _remoteHits.Count && _remoteHits[count].Hit.Tick <= Tick)
            {
                var record = _remoteHits[count++];
                var hit = record.Hit;
                _battle.Observer?.HitProcessed(new HitObservation(hit, Tick, LocalHitTarget(hit) != null));
                RecordAppliedHit(record.SenderOwner, hit.Sequence);
                if (hit.TargetIsBullet)
                {
                    ApplyBulletContact(hit);
                    continue;
                }
                if (hit.ContactState != HitContactState.End) MarkContact(hit);
                if (hit.ImpactKind != HitImpactKind.DamageOverTime)
                {
                    if (hit.ContactState != HitContactState.End) AddRemoteDamage(hit, hit.Amount);
                    // The owner applies the push when the record arrives, late by the link delay.
                    if (hit.HasPush)
                    {
                        var target = LocalHitTarget(hit);
                        if (target != null) _battle.ApplyPush(target, hit.Impulse, hit.AngularImpulse);
                    }
                    continue;
                }

                if (hit.ContactState == HitContactState.Start)
                {
                    _remoteIntervals.Add(new RemoteInterval(hit, hit.Tick + Setup.OwnerDelay(hit.AttackerOwner)));
                }
                else if (hit.ContactState == HitContactState.End)
                {
                    // A contact can stop and restart several times during a blackout.
                    for (var i = _remoteIntervals.Count - 1; i >= 0; --i)
                    {
                        var interval = _remoteIntervals[i];
                        if (interval.EndTick != long.MaxValue || !interval.Hit.SameContact(hit) || interval.Hit.Tick > hit.Tick)
                            continue;
                        interval.EndTick = hit.Tick + Setup.OwnerDelay(hit.AttackerOwner);
                        _remoteIntervals[i] = interval;
                        break;
                    }
                }
                // Stay records do not open or extend an interval. Its start already supplies the rate.
            }
            if (count > 0) _remoteHits.RemoveRange(0, count);

            for (var i = 0; i < _remoteIntervals.Count;)
            {
                var interval = _remoteIntervals[i];
                if (LocalHitTarget(interval.Hit) == null)
                {
                    _remoteIntervals.RemoveAt(i);
                    continue;
                }
                var through = Math.Min(Tick + 1, interval.EndTick);
                if (through > interval.NextTick)
                {
                    MarkContact(interval.Hit);
                    var amount = IntervalDamage(interval.Hit, interval.NextTick - interval.StartTick,
                        through - interval.StartTick);
                    if (interval.Hit.Effect == HitEffect.SlowDown)
                        ContactSystem.ApplySlowDown(Physics, LocalHitTarget(interval.Hit),
                            interval.Hit.Amount * Battle.TickDuration, through - interval.NextTick);
                    else if (interval.Hit.IsPushInterval) PushInterval(interval.Hit, through - interval.NextTick);
                    else
                    {
                        if (interval.Hit.Falloff) amount *= CopyFalloff(ref interval);
                        AddRemoteDamage(interval.Hit, (float)Math.Min(float.MaxValue, amount));
                        _battle.Observer?.BeamDamage(new BeamDamageObservation(interval.Hit, Tick, interval.NextTick,
                            through, (float)Math.Min(float.MaxValue, amount)));
                    }
                    interval.NextTick = through;
                }
                if (interval.EndTick <= Tick + 1) _remoteIntervals.RemoveAt(i);
                else { _remoteIntervals[i] = interval; ++i; }
            }
        }

        // The damage of an interval's ticks [from, to), counted from its first tick (0): the rate per tick, or the
        // progressive ramp, which grows from the first tick.
        internal static double IntervalDamage(in ResolvedHit hit, long from, long to) =>
            hit.Effect == HitEffect.ProgressiveDamage || hit.Effect == HitEffect.ProgressiveDamageIgnoringShield
                ? ImpactPayload.RampDamage(hit.Amount, hit.RampTime, from, to)
                : (double)(to - from) * hit.Amount * Battle.TickDuration;

        // A push over time: this device's copy of the attacker gives its velocity (Push) or its centre (RadialPush) at
        // each tick. Without a copy nothing pushes.
        private void PushInterval(in ResolvedHit hit, long ticks)
        {
            var target = LocalHitTarget(hit);
            if (target == null || !TryGetCopy(hit.AttackerId, out var index)) return;
            ref readonly var bullet = ref _world.Bullets[index];
            var power = hit.Amount * Battle.TickDuration * ticks;
            var origin = Physics.GetPosition(target.Body);
            Vec2 impulse;
            if (hit.Effect == HitEffect.Push)
            {
                if (bullet.IsBeam) return;
                impulse = power * Physics.GetBulletVelocity(bullet.Body);
            }
            else
            {
                if (hit.Falloff) power *= ImpactApplier.Falloff(Physics, bullet, origin, target.Definition.Scale);
                impulse = power * Physics.Torus.Delta(ImpactApplier.PushCentre(Physics, bullet), origin).Normalized;
            }
            _battle.ApplyPush(target, impulse);
        }

        // The falloff of a damage interval in this tick, from this device's copy of the attacker; without a copy, the
        // last one it had.
        private float CopyFalloff(ref RemoteInterval interval)
        {
            var target = LocalHitTarget(interval.Hit);
            if (target != null && TryGetCopy(interval.Hit.AttackerId, out var index))
                interval.Falloff = ImpactApplier.Falloff(Physics, _world.Bullets[index], Physics.GetPosition(target.Body),
                    target.Definition.Scale);
            return interval.Falloff;
        }

        // The predicting device's falloff of its own attacker on the target's copy; 1 without either.
        private float PredictedFalloff(in ResolvedHit hit)
        {
            var target = _world.FindShip(hit.TargetId);
            return target != null && TryGetCopy(hit.AttackerId, out var index)
                ? ImpactApplier.Falloff(Physics, _world.Bullets[index], Physics.GetPosition(target.Body), target.Definition.Scale)
                : 1f;
        }

        private bool TryGetCopy(EntityId attacker, out int index)
        {
            index = -1;
            return _world.Entities.TryGet(attacker, out var handle) && _world.Bullets.TryGet(handle, out index);
        }

        // A remote attacker's contact on a local ship: the stealth rule counts it when it arrives. A contact on a
        // shield does not count.
        private void MarkContact(in ResolvedHit hit)
        {
            var ship = LocalHitTarget(hit);
            if (ship != null && hit.TargetShape < ship.ShapeCount) ship.LastContactTick = Tick;
        }

        // The shape is a hull part or a shield device's.
        private ShipEntity LocalHitTarget(in ResolvedHit hit)
        {
            var ship = _world.FindShip(hit.TargetId);
            return ship != null && ship.Owner == hit.TargetOwner && Setup.IsLocalOwner(ship.Owner) &&
                (hit.TargetShape < ship.ShapeCount || ShieldRules.IsShieldShape(ship, hit.TargetShape)) ? ship : null;
        }

        // A drain joins the target's pending effects; only damage makes a hit event. On a shield that is on, damage and
        // shield drains and recharges pay its energy; the attacker sent the other effects already as a shield takes
        // them. A shield that is off by now lets the hit reach the hull (hits in flight count).
        // The remote attacker is this device's copy of a black hole. Without a copy the death keeps its effects.
        private bool IsDevourCopy(EntityId attacker) =>
            _world.Entities.TryGet(attacker, out var handle) && _world.Bullets.TryGet(handle, out var index) &&
            !_world.Bullets[index].IsBeam && _world.Bullets[index].Definition.Payload.Devour;

        private static bool IsDamage(HitEffect effect) => effect == HitEffect.Damage ||
            effect == HitEffect.DamageIgnoringShield || effect == HitEffect.ProgressiveDamage ||
            effect == HitEffect.ProgressiveDamageIgnoringShield;

        private void AddRemoteDamage(in ResolvedHit hit, float amount)
        {
            var ship = LocalHitTarget(hit);
            // A black hole kills a drone; Submit accepts the record on drones only.
            if (ship != null && hit.Effect == HitEffect.Devour)
            {
                if (ship.IsDrone && !ship.IsDecoy) _battle.QueueDeath(ship.Id, DeathEffect.None);
                return;
            }
            if (ship == null || !(amount > 0f)) return;
            if (IsDamage(hit.Effect) && IsDevourCopy(hit.AttackerId)) ship.DevourDamageTick = Tick;
            var shield = hit.TargetShape >= ship.ShapeCount ? ShieldRules.Find(ship, hit.TargetShape) : null;
            if (shield != null)
            {
                shield.LastHitTick = Tick;
                switch (hit.Effect)
                {
                    case HitEffect.ShieldDrain:
                        shield.AddPendingDrain(ship, amount);
                        return;
                    case HitEffect.ShieldRecharge:
                        shield.AddPendingRecharge(ship, amount);
                        return;
                    case HitEffect.DamageIgnoringShield:
                        shield.RequestDrop(ship);
                        return;
                    case HitEffect.Damage:
                    case HitEffect.ProgressiveDamage:
                        shield.AddPendingDamage(ship, hit.DamageType, amount);
                        _world.Events.Add(BattleEvent.RemoteHit(BattleId, Tick, _world.Events.Count, hit, amount));
                        return;
                }
            }
            switch (hit.Effect)
            {
                case HitEffect.Repair:
                    ship.AddPendingRepair(amount);
                    break;
                case HitEffect.EnergyRecharge:
                    ship.AddPendingRecharge(amount, 0f);
                    break;
                case HitEffect.ShieldRecharge:
                    ship.AddPendingRecharge(0f, amount);
                    break;
                case HitEffect.SlowDown:
                    ContactSystem.ApplySlowDown(Physics, ship, amount);
                    break;
                case HitEffect.Roll:
                    ContactSystem.ApplyRoll(Physics, ship, amount);
                    break;
                case HitEffect.Teleport:
                    ContactSystem.ApplyTeleport(Physics, ship, amount);
                    break;
                case HitEffect.EnergyDrain:
                    ship.AddPendingDrain(amount, 0f);
                    break;
                case HitEffect.ShieldDrain:
                    ship.AddPendingDrain(0f, amount);
                    break;
                default:
                    ship.AddPendingDamage(hit.DamageType, amount, hit.Effect == HitEffect.DamageIgnoringShield ||
                        hit.Effect == HitEffect.ProgressiveDamageIgnoringShield);
                    _world.Events.Add(BattleEvent.RemoteHit(BattleId, Tick, _world.Events.Count, hit, amount));
                    break;
            }
        }

        // A contact between bullets, or between point defense and a bullet, counts if either owner's device sees it
        // (docs/combat_simulator/behaviour_changes.md, "Bullet kill authority"). The device that saw it sends the
        // contact on a remote bullet to that bullet's owner.
        internal void ClaimBulletContact(EntityId attacker, int attackerOwner, int deviceIndex, in BulletEntity target,
            HitImpactKind kind, float amount)
        {
            if (!Setup.HasRemoteOwners || !Setup.IsLocalOwner(attackerOwner) || Setup.IsLocalOwner(target.Owner)) return;
            _outgoingHits.AddBulletContact(new ResolvedHit(BattleId, Tick, attacker, attackerOwner, deviceIndex, target.Id,
                target.Owner, 0, HitContactState.Start, kind, amount, targetIsBullet: true));
        }

        // The owner applies a received contact to its bullet if the bullet is still alive. A projectile or ray deals its
        // damage once: this device's own contact with the same attacker (and tick, for a ray) already dealt it.
        private void ApplyBulletContact(in ResolvedHit hit)
        {
            if (!_world.Entities.TryGet(hit.TargetId, out var handle)) return;
            if (handle.Kind == EntityKind.RepairBot)
            {
                _world.RepairBots.ApplyHit(hit, _world.RepairBots.Get(handle));
                return;
            }
            if (handle.Kind == EntityKind.Satellite)
            {
                _world.SatelliteStore.ApplyHit(hit, _world.SatelliteStore.Get(handle));
                return;
            }
            if (handle.Kind == EntityKind.Segment)
            {
                _tails.ApplySegmentContact(hit, _world.Segments.Get(handle));
                return;
            }
            if (handle.Kind == EntityKind.Ship)
            {
                var decoy = _world.Ships.Get(handle);
                if (decoy != null && decoy.IsDecoy) _world.Decoys.ApplyHit(hit, decoy);
                return;
            }
            if (hit.Effect == HitEffect.Teleport || hit.Effect == HitEffect.Devour) return;
            if (!_world.Bullets.TryGet(handle, out var index)) return;
            ref readonly var bullet = ref _world.Bullets[index];
            if (bullet.Owner != hit.TargetOwner || !Setup.IsLocalOwner(bullet.Owner)) return;
            // A contact that stops the bullet counts once for its Hit triggers, even if this device saw it too.
            var stops = bullet.PendingRemoval == RemovalReason.None;
            switch (hit.ImpactKind)
            {
                case HitImpactKind.Disarm:
                    if (!bullet.Definition.CanBeDisarmed)
                    {
                        // The zap still counts as a contact; the bullet flies on.
                        if (_contacts.Record(hit.AttackerId, hit.TargetId, hit.Tick)) _triggers.AddPendingHit(index);
                        _world.Events.Add(BattleEvent.RemoteDisarm(BattleId, Tick, _world.Events.Count, hit));
                        break;
                    }
                    if (stops) _triggers.AddPendingHit(index);
                    _world.Bullets.MarkRemoval(handle, RemovalReason.Disposal);
                    _world.Events.Add(BattleEvent.RemoteDisarm(BattleId, Tick, _world.Events.Count, hit));
                    break;
                case HitImpactKind.Stop:
                    // A stop with a device index is a gravity wave: no Hit trigger.
                    if (stops && hit.DeviceIndex < 0) _triggers.AddPendingHit(index);
                    _world.Bullets.MarkRemoval(handle, RemovalReason.Death);
                    break;
                default:
                    if (!_contacts.Record(hit.AttackerId, hit.TargetId,
                        hit.ImpactKind == HitImpactKind.DamageOverTime ? hit.Tick : -1)) break;
                    _world.Bullets.AddDamage(handle, hit.Amount);
                    _triggers.AddPendingHit(index);
                    _world.Events.Add(BattleEvent.RemoteHit(BattleId, Tick, _world.Events.Count, hit, hit.Amount));
                    break;
            }
        }

        // A local attacker's contact on a remote bullet or segment goes to the target's owner.
        internal void SendBulletContact(in ResolvedHit hit) => _outgoingHits.AddBulletContact(hit);

        // The last hit sequence of the sender that this stage has processed; corrections acknowledge it.
        // Records refused at Submit leave gaps; the next processed record covers them.
        internal ulong AppliedHitSequence(int sender) =>
            _appliedHitSequences.TryGetValue(sender, out var sequence) ? sequence : 0;

        private void RecordAppliedHit(int sender, ulong sequence)
        {
            if (sequence > AppliedHitSequence(sender)) _appliedHitSequences[sender] = sequence;
        }

        private struct RemoteInterval
        {
            public readonly ResolvedHit Hit;
            // The local tick of the owner's first contact tick.
            public readonly long StartTick;
            public long NextTick;
            public long EndTick;
            // The last falloff from the attacker's copy (Falloff intervals).
            public float Falloff;

            public RemoteInterval(ResolvedHit hit, long nextTick)
            {
                Hit = hit;
                StartTick = nextTick;
                NextTick = nextTick;
                EndTick = long.MaxValue;
                Falloff = 1f;
            }
        }

        private readonly List<RemoteInterval> _remoteIntervals = new List<RemoteInterval>();
        private readonly Dictionary<int, ulong> _appliedHitSequences = new Dictionary<int, ulong>();
    }
}
