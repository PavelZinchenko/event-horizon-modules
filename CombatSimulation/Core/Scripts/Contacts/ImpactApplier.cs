using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Stage 9: the effects of one accepted bullet or beam contact on a ship, a drone or a shield (ImpactPayload). The
    // delivery sets the frame: a hit applies each entry once at full power; damage over time and an OverTime beam apply
    // it per tick, x the tick duration. Roll, teleport and the drone owner change act on contact entry only. The entries
    // keep database order: slow-down and roll change the velocity at once, as legacy does, and the push waits for the
    // end of the contact, as the legacy Impact does. Damage sums per type and falloff before it reaches the target.
    internal sealed class ImpactApplier
    {
        public ImpactApplier(BattleWorld world, BattleNetwork network)
        {
            _world = world;
            _network = network;
        }

        private BattleSetup Setup => _world.Setup;
        private BattleId BattleId => _world.BattleId;
        private long Tick => _world.Tick;
        private PhysicsWorld Physics => _world.Physics;

        public void BeginStep()
        {
            var previous = _previousEntries;
            _previousEntries = _currentEntries;
            _currentEntries = previous;
            _currentEntries.Clear();
        }

        // True in the first tick of a contact: the pair was not in contact in the previous tick.
        public bool Entered(in ContactCandidate hit)
        {
            var pair = new EntityPair(hit.Attacker, hit.Target);
            return _currentEntries.Add(pair) && !_previousEntries.Contains(pair);
        }

        // A contact of the bullet or beam at index on a ship target, or on its shield (shield not null). A shield takes
        // no push, slow-down, roll, capture, siphon or lifetime restore; its damage pays the shield's energy at stage 10.
        // A remote target's copy takes the same damage and push as a prediction, and the records go to its owner.
        public BattleEventAuthority ApplyToShip(in ContactCandidate hit, int index, ShipEntity target, ShieldDevice shield)
        {
            ref readonly var attacker = ref _world.Bullets[index];
            var owner = attacker.Owner;
            var credit = attacker.SourceUnit;
            var deviceIndex = attacker.DeviceIndex;
            var attackerShip = attacker.SourceShipId;
            var hostile = Allegiances.IsHostile(attacker.Allegiance, target.Allegiance);
            var beam = attacker.IsBeam;
            var payload = beam ? attacker.BeamDefinition.Payload : attacker.Definition.Payload;
            var overTime = (beam ? attacker.BeamDefinition.Impact : attacker.Definition.Impact) == BulletImpact.OverTime;
            var kind = overTime ? HitImpactKind.DamageOverTime :
                !beam && attacker.Definition.IsMissile ? HitImpactKind.Impact : HitImpactKind.Energy;
            var scale = overTime ? Battle.TickDuration : 1f;
            var falloff = payload.HasFalloff ? hit.Falloff : 1f;
            // A bullet over time sends shape 0, so the interval stays one contact while it moves over the hull parts.
            var shape = overTime && !beam && shield == null ? 0 : hit.TargetShapeOrder;
            var impulse = Vec2.Zero;
            var spin = 0f;
            if (shield == null)
            {
                var origin = Physics.GetPosition(target.Body);
                impulse = PushImpulse(attacker, origin, falloff, scale) + hit.Momentum;
                spin = MomentumSpin(hit, origin);
            }
            var rampTicks = !payload.HasRamp ? 0L :
                beam ? Tick - attacker.RampTick : BulletStore.RampTicks(attacker, hit.Target, Tick);
            CollectDamage(payload, hit, scale, falloff, hostile, overTime, rampTicks);

            var authority = _world.Authority(owner);
            if (authority != BattleEventAuthority.Committed) return authority;
            var remote = !Setup.IsLocalOwner(target.Owner);
            var first = _groups.Count > 0 ? _groups[0] : new DamageGroup { Type = payload.PrimaryDamageType, Entry = -1 };
            if (shield != null && payload.IgnoreShield)
            {
                // Legacy IgnoresShield on a shield: the hit is lost and the shield turns off.
                if (!remote) shield.RequestDrop(target);
                else
                    _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex,
                        hit.Target, target.Owner, shape, HitContactState.Start, kind, first.Amount,
                        damageType: (byte)first.Type, effect: HitEffect.DamageIgnoringShield, entry: Entry(first.Entry),
                        falloff: overTime && first.Falloff));
                return authority;
            }

            ApplyMotion(hit, index, target, shield, payload, owner, deviceIndex, shape, kind, scale, remote);

            // A ship that dies of a black hole's damage in this tick dies without death effects.
            if (payload.Devour && !remote) target.DevourDamageTick = Tick;
            var damageEffect = payload.IgnoreShield ? HitEffect.DamageIgnoringShield : HitEffect.Damage;
            // A hit without damage still needs a record to carry its push.
            if (_groups.Count == 0 && !overTime && (impulse.X != 0f || impulse.Y != 0f || spin != 0f)) _groups.Add(first);
            for (var g = 0; g < _groups.Count; ++g)
            {
                var group = _groups[g];
                AddPendingDamage(target, shield, group.Type, group.Damage, payload.IgnoreShield, credit, hostile);
                // The push of a hit on a remote target travels in the first record; over time, as its own intervals.
                // An interval with falloff carries the full rate: the target owner scales it each tick.
                var pushes = g == 0 && !overTime;
                if (remote)
                    _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex,
                        hit.Target, target.Owner, shape, HitContactState.Start, kind, group.Amount,
                        damageType: (byte)group.Type, impulse: pushes ? impulse : Vec2.Zero, effect: damageEffect,
                        angularImpulse: pushes ? spin : 0f, entry: Entry(group.Entry), falloff: overTime && group.Falloff));
            }
            // The ramp is in this tick's damage; its interval on shape 0 lasts while the contact goes on, so the target
            // owner counts the ramp from its first tick.
            if (remote) SendRamps(hit, owner, deviceIndex, target, shield, shape, kind, payload);

            // The push, also on a remote target's copy as a prediction.
            if (impulse.X != 0f || impulse.Y != 0f || spin != 0f) ApplyPush(target, impulse, spin);
            if (remote && overTime && shield == null) SendPushes(hit, owner, deviceIndex, target, shape, kind, payload, beam);
            ApplySupport(hit, target, shield, payload, owner, deviceIndex, shape, kind, scale, hostile, remote, credit);
            if (shield == null)
            {
                // Legacy SiphonHitPointsAction heals only from ships and drones, from its own damage.
                if (!target.IsDecoy)
                {
                    var entries = payload.Entries;
                    for (var i = 0; i < entries.Count; ++i)
                    {
                        var entry = entries[i];
                        if (entry.Kind == ImpactKind.Siphon && entry.Factor > 0f)
                            Siphon(attackerShip, target, entry.DamageType,
                                entry.Power * (entry.Falloff ? falloff : 1f) * scale * entry.Factor);
                    }
                }
                // A hit restores Restore seconds; over time, Restore seconds per second: Restore ticks per tick.
                if (payload.Restore > 0f)
                    RestoreLifetime(ref _world.Bullets[index], overTime ? payload.Restore : TickTime.Ticks(payload.Restore));
            }
            return authority;
        }

        // Slow-down, the drone owner change, roll and teleport, in payload order. Motion changes precede the push,
        // both here and in the outgoing record order.
        private void ApplyMotion(in ContactCandidate hit, int index, ShipEntity target, ShieldDevice shield,
            ImpactPayload payload, int owner, int deviceIndex, int shape, HitImpactKind kind, float scale, bool remote)
        {
            var entered = 0;
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                switch (entry.Kind)
                {
                    case ImpactKind.SlowDown:
                        if (shield != null || !(entry.Power > 0f)) break;
                        ContactSystem.ApplySlowDown(Physics, target, entry.Power * scale);
                        if (remote)
                            AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.SlowDown, entry.Power, i);
                        break;
                    case ImpactKind.CaptureDrones:
                    case ImpactKind.DriveDronesCrazy:
                        if (Setup.HasRemoteOwners || !target.IsDrone || shield != null || !Entered(hit, ref entered)) break;
                        ref readonly var source = ref _world.Bullets[index];
                        var crazy = entry.Kind == ImpactKind.DriveDronesCrazy;
                        _world.SetAllegiance(target, crazy ? Allegiance.Undefined : source.Allegiance);
                        target.MothershipOverride = crazy ? default(EntityId) : source.SourceShipId;
                        break;
                    case ImpactKind.Roll:
                        if (shield != null || !(entry.Power > 0f) || !Entered(hit, ref entered)) break;
                        var degrees = entry.Power / (float)Math.Sqrt(target.Definition.Mass) * 180f;
                        ContactSystem.ApplyRoll(Physics, target, degrees);
                        if (remote)
                            AddEffectRecord(hit, owner, deviceIndex, target, shape, HitImpactKind.Energy, HitEffect.Roll,
                                degrees, i);
                        break;
                    case ImpactKind.Teleport:
                        if (!(entry.Power > 0f) || target.Definition.TeleportImmune || !Entered(hit, ref entered)) break;
                        if (remote)
                            AddEffectRecord(hit, owner, deviceIndex, target, shape, HitImpactKind.Energy, HitEffect.Teleport,
                                entry.Power, i);
                        // The target owner moves it; copies follow position corrections. Predicting the jump lets an
                        // older correction put it back in the rift and create another hit.
                        else ContactSystem.ApplyTeleport(Physics, target, entry.Power);
                        break;
                }
            }
        }

        // Drains, repair and recharge. Through a shield, an energy drain or recharge loses 75%; a shield drain or
        // recharge also counts in the shield's energy cost (legacy EnergyShieldDamageHandler).
        private void ApplySupport(in ContactCandidate hit, ShipEntity target, ShieldDevice shield, ImpactPayload payload,
            int owner, int deviceIndex, int shape, HitImpactKind kind, float scale, bool hostile, bool remote, Unit credit)
        {
            var energyShare = shield != null ? ShieldRules.EnergyDrainShare : 1f;
            var energyDrain = (payload.Sum(ImpactKind.EnergyDrain) +
                (hostile ? Factors(payload, ImpactKind.RechargeEnergy) : 0f)) * energyShare;
            var shieldDrain = payload.Sum(ImpactKind.ShieldDrain) + (hostile ? Factors(payload, ImpactKind.RechargeShield) : 0f);
            if (energyDrain > 0f || shieldDrain > 0f)
            {
                if (shield == null) target.AddPendingDrain(energyDrain * scale, shieldDrain * scale);
                else
                {
                    target.AddPendingDrain(energyDrain * scale, 0f);
                    shield.AddPendingDrain(target, shieldDrain * scale);
                }
                if (remote)
                {
                    AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.EnergyDrain, energyDrain);
                    AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.ShieldDrain, shieldDrain);
                }
            }
            if (hostile) return;

            var repair = payload.Sum(ImpactKind.Repair);
            var energyRecharge = payload.Sum(ImpactKind.RechargeEnergy);
            var shieldRecharge = payload.Sum(ImpactKind.RechargeShield);
            target.AddPendingRepair(repair * scale);
            if (!remote) PerformanceLedger.AddRepair(credit, repair * scale);
            if (shield == null) target.AddPendingRecharge(energyRecharge * scale, shieldRecharge * scale);
            else
            {
                target.AddPendingRecharge(energyRecharge * energyShare * scale, 0f);
                shield.AddPendingRecharge(target, shieldRecharge * scale);
            }
            if (remote)
            {
                AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.Repair, repair);
                AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.EnergyRecharge,
                    energyRecharge * energyShare);
                AddEffectRecord(hit, owner, deviceIndex, target, shape, kind, HitEffect.ShieldRecharge, shieldRecharge);
            }
        }

        // A beam's ramp entries: one interval each, on shape 0 or the shield's shape, with the full ramp per second.
        private void SendRamps(in ContactCandidate hit, int owner, int deviceIndex, ShipEntity target, ShieldDevice shield,
            int shape, HitImpactKind kind, ImpactPayload payload)
        {
            if (!payload.HasRamp) return;
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                if (entry.Kind != ImpactKind.ProgressiveDamage || !(entry.Power > 0f)) continue;
                _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex, hit.Target,
                    target.Owner, shield != null ? shape : 0, HitContactState.Start, kind, entry.Power,
                    damageType: (byte)entry.DamageType, effect: payload.IgnoreShield
                        ? HitEffect.ProgressiveDamageIgnoringShield : HitEffect.ProgressiveDamage,
                    rampTime: entry.Factor, entry: Entry(i)));
            }
        }

        // A push over time on a remote ship: one interval per entry with the power per second. The target owner pushes
        // each tick from its copy of the attacker (BattleNetwork.AccumulateRemoteDamage). A beam has no velocity of
        // its own, so its Push entries push nothing.
        private void SendPushes(in ContactCandidate hit, int owner, int deviceIndex, ShipEntity target, int shape,
            HitImpactKind kind, ImpactPayload payload, bool beam)
        {
            if (!payload.HasPush) return;
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                if (entry.Power == 0f || entry.Kind != ImpactKind.RadialPush && (entry.Kind != ImpactKind.Push || beam))
                    continue;
                _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex, hit.Target,
                    target.Owner, shape, HitContactState.Start, kind, entry.Power,
                    effect: entry.Kind == ImpactKind.Push ? HitEffect.Push : HitEffect.RadialPush, entry: Entry(i),
                    falloff: entry.Falloff));
            }
        }

        private static byte Entry(int index) => (byte)Math.Max(0, index);

        // The damage of one contact per type and falloff, in order of the first entry of each: the damage entries
        // after the falloff, the Impulse effect's, repair's on a hostile target, and a beam's ramp (local damage only:
        // its own record carries the ramp). Amount is the record's: per second over time.
        private void CollectDamage(ImpactPayload payload, in ContactCandidate hit, float scale, float falloff,
            bool hostile, bool overTime, long rampTicks)
        {
            _groups.Clear();
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                switch (entry.Kind)
                {
                    case ImpactKind.Damage:
                    case ImpactKind.Siphon:
                    case ImpactKind.Devour:
                        var damage = entry.Power * (entry.Falloff ? falloff : 1f);
                        AddDamage(entry.DamageType, entry.Falloff, i, overTime ? entry.Power : damage, damage * scale);
                        break;
                    case ImpactKind.Impulse:
                        if (overTime) break;
                        var momentumDamage = (entry.Power * hit.Velocity).Length * entry.Factor;
                        if (momentumDamage > 0f) AddDamage(entry.DamageType, false, i, momentumDamage, momentumDamage);
                        break;
                    case ImpactKind.Repair:
                        if (hostile && entry.Factor > 0f)
                            AddDamage(entry.DamageType, false, i, entry.Factor, entry.Factor * scale);
                        break;
                    case ImpactKind.ProgressiveDamage:
                        var ramp = ImpactPayload.RampTick(entry.Power, entry.Factor, rampTicks);
                        if (ramp > 0f) AddDamage(entry.DamageType, false, i, 0f, ramp);
                        break;
                }
            }
        }

        private void AddDamage(int type, bool falloff, int entry, float amount, float damage)
        {
            for (var g = 0; g < _groups.Count; ++g)
            {
                var group = _groups[g];
                if (group.Type != type || group.Falloff != falloff) continue;
                group.Amount += amount;
                group.Damage += damage;
                _groups[g] = group;
                return;
            }
            _groups.Add(new DamageGroup { Type = type, Falloff = falloff, Entry = entry, Amount = amount, Damage = damage });
        }

        private static float Factors(ImpactPayload payload, ImpactKind kind)
        {
            var sum = 0f;
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
                if (entries[i].Kind == kind) sum += entries[i].Factor;
            return sum;
        }

        private bool Entered(in ContactCandidate hit, ref int entered)
        {
            if (entered == 0) entered = Entered(hit) ? 1 : -1;
            return entered > 0;
        }

        // A shield shape's damage pays the shield's energy at stage 10. The attacker's unit gets the performance
        // credit.
        public void AddPendingDamage(ShipEntity target, ShieldDevice shield, int type, float amount, bool ignoreShield,
            Unit credit, bool hostile)
        {
            if (shield != null) shield.AddPendingDamage(target, type, amount);
            else target.AddPendingDamage(type, amount, ignoreShield);
            _world.Performance.AddDamage(target, credit, amount, hostile);
        }

        // A ship effect on a remote target: its own record, or its own interval with the rate as amount. Entry names
        // the payload entry of an effect that can repeat; summed effects name 0.
        private void AddEffectRecord(in ContactCandidate hit, int owner, int deviceIndex, ShipEntity target, int shape,
            HitImpactKind kind, HitEffect effect, float amount, int entry = 0)
        {
            if (amount > 0f)
                _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex, hit.Target,
                    target.Owner, shape, HitContactState.Start, kind, amount, effect: effect, entry: Entry(entry)));
        }

        // Legacy SiphonHitPointsAction: the attacker's ship regains the damage less the target's armor resistance of
        // its type, whatever the target's shield absorbs. The attacker's owner heals its own ship; a copy follows
        // corrections, so no record travels.
        private void Siphon(EntityId attackerShip, ShipEntity target, int damageType, float damage)
        {
            var ship = _world.FindShip(attackerShip);
            if (ship == null || !Setup.IsLocalOwner(ship.Owner)) return;
            var resistance = DamageSystem.ArmorResistance(Setup.DamageTypes, target.Definition, damageType,
                target.ResistanceShare);
            ship.AddPendingRepair(damage * (1f - resistance));
        }

        // Legacy RestoreLifeAction on the attacker's owner: the expiry moves back by the restored ticks, at most to a
        // full lifetime from this tick (Lifetime.Restore stops the elapsed time at 0). A fraction of a tick waits for
        // the next contact. A copy follows the owner's removal record, so no record travels.
        private void RestoreLifetime(ref BulletEntity bullet, double ticks)
        {
            var total = bullet.RestoreCarry + ticks;
            var whole = Math.Floor(total);
            var cap = Tick + bullet.LifetimeCapTicks - 1;
            if (whole >= cap - bullet.ExpiryTick)
            {
                bullet.ExpiryTick = Math.Max(bullet.ExpiryTick, cap);
                bullet.RestoreCarry = 0f;
                return;
            }
            bullet.ExpiryTick += (long)whole;
            bullet.RestoreCarry = (float)(total - whole);
        }

        // Legacy PushAction: the impulse acts at the target's origin, so it never turns the target. The angular impulse
        // adds the spin of an Impulse effect's off-centre hit (MomentumSpin).
        public void ApplyPush(ShipEntity target, Vec2 impulse, float angularImpulse = 0f)
        {
            Physics.ApplyImpulse(target.Body, impulse, Physics.GetPosition(target.Body));
            if (angularImpulse != 0f) Physics.ApplyAngularImpulse(target.Body, angularImpulse);
        }

        // Legacy StrikeAction pushes at the contact point (AddForceAtPosition). With the momentum at the target's
        // origin, this angular impulse gives the same motion: cross(point - origin, momentum).
        public float MomentumSpin(in ContactCandidate hit, Vec2 origin) =>
            hit.Momentum.X == 0f && hit.Momentum.Y == 0f ? 0f
                : Vec2.Cross(Physics.Torus.Delta(origin, hit.Point), hit.Momentum);

        // Legacy PushAction (Push x the bullet velocity) plus RadialPushAction: away from the bullet centre toward the
        // target's origin, x scale (the tick over time). Legacy applies the radial impulse at the bullet centre; that
        // point lies on the same line through the origin, so the torque is the same.
        public Vec2 PushImpulse(in BulletEntity bullet, Vec2 target, float falloff, float scale = 1f)
        {
            var payload = bullet.IsBeam ? bullet.BeamDefinition.Payload : bullet.Definition.Payload;
            if (!payload.HasPush) return Vec2.Zero;
            var entries = payload.Entries;
            var push = 0f;
            var radial = 0f;
            for (var i = 0; i < entries.Count; ++i)
            {
                var entry = entries[i];
                if (entry.Kind == ImpactKind.Push) push += entry.Power;
                else if (entry.Kind == ImpactKind.RadialPush) radial += entry.Power * (entry.Falloff ? falloff : 1f);
            }
            // A beam rides on its ship: legacy PushAction reads its own velocity, which is zero, and RadialPushAction
            // pushes from its origin.
            var impulse = Vec2.Zero;
            if (push != 0f && !bullet.IsBeam) impulse = push * scale * Physics.GetBulletVelocity(bullet.Body);
            if (radial != 0f)
                impulse += radial * scale * Physics.Torus.Delta(PushCentre(Physics, bullet), target).Normalized;
            return impulse;
        }

        // The push of a bullet or beam contact on a target other than a ship: its push entries at the target's origin
        // (one tick of them over time) and its momentum.
        public Vec2 ContactImpulse(in ContactCandidate hit, in BulletEntity bullet, Vec2 origin)
        {
            var payload = bullet.IsBeam ? bullet.BeamDefinition.Payload : bullet.Definition.Payload;
            var overTime = (bullet.IsBeam ? bullet.BeamDefinition.Impact : bullet.Definition.Impact) == BulletImpact.OverTime;
            return PushImpulse(bullet, origin, payload.HasFalloff ? hit.Falloff : 1f, overTime ? Battle.TickDuration : 1f) +
                hit.Momentum;
        }

        // The point a radial push acts from: the bullet centre, or the beam origin.
        internal static Vec2 PushCentre(PhysicsWorld physics, in BulletEntity bullet) =>
            bullet.IsBeam ? bullet.BeamOrigin : physics.GetBulletPosition(bullet.Body);

        // The falloff of a contact at the target's present origin: a beam's around its origin, a bullet's around its
        // centre at its present scale.
        internal static float Falloff(PhysicsWorld physics, in BulletEntity bullet, Vec2 target, float targetScale)
        {
            var distance = physics.Torus.Delta(PushCentre(physics, bullet), target).Length;
            return bullet.IsBeam ? bullet.BeamDefinition.Falloff(distance, targetScale) : bullet.Falloff(distance, targetScale);
        }

        private struct DamageGroup
        {
            public int Type;
            public bool Falloff;
            // The first payload entry of the group; -1 for a group without an entry.
            public int Entry;
            public float Amount;
            public float Damage;
        }

        private readonly BattleWorld _world;
        // Null without remote owners.
        private readonly BattleNetwork _network;
        private readonly List<DamageGroup> _groups = new List<DamageGroup>(4);
        private HashSet<EntityPair> _previousEntries = new HashSet<EntityPair>();
        private HashSet<EntityPair> _currentEntries = new HashSet<EntityPair>();
    }
}
