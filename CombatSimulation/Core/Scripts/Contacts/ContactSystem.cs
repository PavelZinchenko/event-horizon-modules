using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Contacts. Stage 6: the beam, beam bolt, point-defense and gravity-wave queries. Stage 8: every source adds its
    // contact candidates. Stage 9: the resolver accepts them in key order, and each accepted contact reaches its
    // target: pending damage and a push on a ship, damage or removal on a bullet, a queued hit on a tail segment, damage
    // and a push on an asteroid, a repair bot or a destructible satellite. Stage 10 applies the damage (DamageSystem).
    internal sealed class ContactSystem
    {
        public ContactSystem(BattleWorld world, Battle battle, WormTails tails, BulletTriggers triggers,
            BattleNetwork network, BulletContactLedger ledger)
        {
            _world = world;
            _battle = battle;
            _tails = tails;
            _triggers = triggers;
            _network = network;
            _ledger = ledger;
            _applier = new ImpactApplier(world, network);
        }

        private BattleSetup Setup => _world.Setup;
        private BattleId BattleId => _world.BattleId;
        private long Tick => _world.Tick;
        private PhysicsWorld Physics => _world.Physics;

        public ContactResolver Resolver => _resolver;
        public RammingTracker Ramming => _ramming;
        public BeamQueries Beams => _beams;
        public BulletContactLedger Ledger => _ledger;

        // Stage 6.
        public void RunQueries()
        {
            _beams.Run(_battle);
            _bolts.Run(_battle);
            _pointDefense.Run(_battle);
            _gravityWaves.Run(_battle);
        }

        // Stage 8. Every source adds its candidates; the resolver sorts them by the contact key.
        public void Collect()
        {
            _bodyContacts.Update(Physics, _world.Shapes, _world.Ships);
            _resolver.BeginStep();
            _beams.Collect(_resolver);
            _bolts.Collect(_resolver);
            _pointDefense.Collect(_resolver);
            _gravityWaves.Collect(_resolver);
            _world.Bullets.CollectHits(Tick, Physics, _world.Shapes, _world.Ships, _world.Segments, _resolver, _world.RepairBots,
                _world.Asteroids, _world.SatelliteStore);
            _world.Bullets.CollectStuckHits(Tick, Physics, _world.Entities, _world.Shapes, _world.Ships, _world.Segments, _resolver,
                _world.RepairBots, _world.Asteroids);
            _ramming.Collect(Physics, _world.Shapes, _world.Ships, _world.Segments, _resolver,
                Setup.DamageTypes.RammingDamageType, _world.RepairBots, _world.Asteroids, _world.SatelliteStore,
                _world.Obstacles);

            var duplicates = _resolver.Sort();
            if (duplicates > 0)
                _world.ReportDefect($"Battle {BattleId}, tick {Tick}: {duplicates} contact candidates share a key.");
        }

        // Stage 9. Ship contacts belong to the attacker; bullet damage belongs to the target bullet.
        public void Resolve()
        {
            _applier.BeginStep();
            _resolver.Resolve();
            _beams.Complete(_battle, _resolver);
            _bolts.Complete(_battle, _resolver);
            _network?.OutgoingHits.BeginContacts();

            var accepted = _resolver.Accepted;
            for (var i = 0; i < accepted.Length; ++i)
            {
                ref readonly var hit = ref accepted[i];
                _battle.ObserveContact(hit);
                if (hit.Kind == ContactKind.Disarm)
                {
                    if (!_world.Bullets.TryGet(hit.TargetHandle, out var disarmed)) continue;
                    // Legacy: point defense is a contact, so Hit triggers run before Disarmed ones. A bullet that cannot
                    // be disarmed counts each zap once, whether this device or a remote one saw it.
                    if (hit.TargetKeepsFlying)
                    {
                        if (_ledger.Record(hit.Attacker, hit.Target, Tick)) _triggers.AddPendingHit(disarmed);
                    }
                    else
                    {
                        if (_world.Bullets[disarmed].PendingRemoval == RemovalReason.None) _triggers.AddPendingHit(disarmed);
                        _world.Bullets.MarkRemoval(hit.TargetHandle, RemovalReason.Disposal);
                    }
                    _world.Events.Add(BattleEvent.DisarmEvent(BattleId, Tick, _world.Events.Count, hit,
                        _world.Authority(_world.Bullets[disarmed].Owner)));
                    var defender = _world.Ships.Get(hit.AttackerHandle);
                    if (defender != null)
                        _network?.ClaimBulletContact(hit.Attacker, defender.Owner, hit.AttackerDeviceIndex,
                            _world.Bullets[disarmed], HitImpactKind.Disarm, 0f);
                    continue;
                }
                if (hit.Kind != ContactKind.Hit) continue;
                if (hit.GravityWave != null && hit.TargetHandle.Kind == EntityKind.Bullet)
                {
                    DestroyByWave(hit);
                    continue;
                }
                // Legacy: a shield hit reaches its ship through Affect, not OnCollision, so it runs no OnHit trigger.
                if (hit.TargetHandle.Kind == EntityKind.Ship && hit.TargetPriority != ShapeHitPriority.Shield) MarkContact(hit);

                // A bullet's ramp follows each target's contact.
                if (_world.Bullets.TryGet(hit.AttackerHandle, out var rampIndex) && !_world.Bullets[rampIndex].IsBeam &&
                    _world.Bullets[rampIndex].Definition.Payload.HasRamp)
                    BulletStore.TouchRamp(ref _world.Bullets[rampIndex], hit.Target, Tick);

                // Keep the first body as the ray endpoint even when this shot already hit it.
                if (hit.Source == ContactSource.Ray && _world.Bullets.TryGet(hit.AttackerHandle, out var beamIndex))
                {
                    ref var beam = ref _world.Bullets[beamIndex];
                    if (beam.IsBeam)
                    {
                        if (beam.BeamDefinition.Impact == BulletImpact.AllTargets)
                        {
                            if (beam.BeamHitTargets == null) beam.BeamHitTargets = new HashSet<EntityId>();
                            if (!beam.BeamHitTargets.Add(hit.Target)) continue;
                        }
                        _triggers.AddPendingHit(beamIndex);
                    }
                }

                // A projectile stops on either copy. Its removal has its own authority flag.
                if (hit.Source != ContactSource.Ray && _world.Bullets.TryGet(hit.AttackerHandle, out var stopped))
                {
                    if (_world.Bullets[stopped].PendingRemoval == RemovalReason.None) _triggers.AddPendingHit(stopped);
                    if (!hit.AttackerPassThrough) _world.Bullets.MarkRemoval(hit.AttackerHandle, RemovalReason.Death);
                }

                BattleEventAuthority authority;
                if (TryDevour(hit, out authority))
                {
                    _world.Events.Add(BattleEvent.HitEvent(BattleId, Tick, _world.Events.Count, hit, authority));
                    continue;
                }
                if (hit.TargetHandle.Kind == EntityKind.Bullet)
                {
                    if (!_world.Bullets.TryGet(hit.TargetHandle, out var index)) continue;
                    ref readonly var targetBullet = ref _world.Bullets[index];
                    authority = _world.Authority(targetBullet.Owner);
                    var attackerBullet = _world.Bullets.TryGet(hit.AttackerHandle, out var attackerIndex);
                    var attackerOwner = attackerBullet ? _world.Bullets[attackerIndex].Owner : _world.Ships.Get(hit.AttackerHandle)?.Owner ?? -1;
                    var ray = hit.Source == ContactSource.Ray;
                    // A ray and damage over time deal one tick per contact; any other contact deals its damage once.
                    var perTick = (ray && (!attackerBullet || !_world.Bullets[attackerIndex].IsBeam ||
                        _world.Bullets[attackerIndex].BeamDefinition.Impact == BulletImpact.OverTime)) || (attackerBullet && !_world.Bullets[attackerIndex].IsBeam &&
                                          _world.Bullets[attackerIndex].Definition.Impact == BulletImpact.OverTime);
                    if (authority == BattleEventAuthority.Committed)
                    {
                        // A remote attacker's contact counts once, whether this device or the attacker's owner saw it.
                        if (Setup.IsLocalOwner(attackerOwner) || _ledger.Record(hit.Attacker, hit.Target, perTick ? Tick : -1))
                        {
                            _world.Bullets.AddDamage(hit.TargetHandle, hit.Damage);
                            if (attackerBullet && !Setup.HasRemoteOwners)
                            {
                                ref readonly var source = ref _world.Bullets[attackerIndex];
                                var payload = source.IsBeam ? source.BeamDefinition.Payload : source.Definition.Payload;
                                if (payload.ChangesDroneOwner && _applier.Entered(hit))
                                    ChangeMissileOwner(ref _world.Bullets[index], source, payload);
                            }
                            _triggers.AddPendingHit(index);
                        }
                        // A remote projectile that stops at a local bullet stops on its owner too.
                        if (attackerBullet && !hit.AttackerPassThrough && !ray)
                            _network?.ClaimBulletContact(hit.Target, targetBullet.Owner, -1, _world.Bullets[attackerIndex],
                                HitImpactKind.Stop, 0f);
                    }
                    else
                    {
                        // Resolver walk damage decides predicted removal without changing remote hit points.
                        if (_resolver.GetStopTime(hit.TargetHandle) < float.PositiveInfinity)
                            _world.Bullets.MarkRemoval(hit.TargetHandle, RemovalReason.Death);
                        if (attackerOwner >= 0)
                            _network?.ClaimBulletContact(hit.Attacker, attackerOwner, hit.AttackerDeviceIndex, targetBullet,
                                perTick ? HitImpactKind.DamageOverTime : HitImpactKind.Impact, hit.Damage);
                    }
                }
                else if (hit.TargetHandle.Kind == EntityKind.RepairBot)
                {
                    var bot = _world.RepairBots.Get(hit.TargetHandle);
                    if (bot == null) continue;
                    authority = _world.Authority(bot.Owner);
                    _world.RepairBots.Resolve(hit, bot);
                }
                else if (hit.TargetHandle.Kind == EntityKind.Satellite)
                {
                    var satellite = _world.SatelliteStore.Get(hit.TargetHandle);
                    if (satellite == null) continue;
                    authority = _world.Authority(satellite.Owner);
                    _world.SatelliteStore.Resolve(hit, satellite);
                }
                else if (_world.Decoys.IsRemoteContact(hit, out var decoy))
                {
                    authority = _world.Authority(decoy.Owner);
                    _world.Decoys.Resolve(hit, decoy);
                }
                else if (hit.TargetHandle.Kind == EntityKind.Segment)
                {
                    var segment = _world.Segments.Get(hit.TargetHandle);
                    if (segment == null) continue;
                    authority = _world.Authority(segment.Owner);
                    _tails.ResolveSegmentHit(hit, segment);
                }
                else if (hit.TargetHandle.Kind == EntityKind.Asteroid)
                {
                    var asteroid = _world.Asteroids.Get(hit.TargetHandle);
                    if (asteroid == null) continue;
                    // Every owner is local in a battle with asteroids.
                    authority = BattleEventAuthority.Committed;
                    var asteroidImpulse = AsteroidImpulse(hit, asteroid, out var asteroidSpin);
                    _world.Asteroids.Resolve(hit, asteroid, asteroidImpulse, asteroidSpin);
                }
                else
                {
                    var target = _world.Ships.Get(hit.TargetHandle);
                    if (target == null) continue;
                    // A contact on a shield shape. Legacy shield units take no push, slow-down, roll, capture, siphon
                    // or lifetime restore; their damage pays the shield's energy at stage 10.
                    var shield = hit.TargetPriority == ShapeHitPriority.Shield ? ShieldRules.Find(target, hit.TargetShapeOrder) : null;
                    if (shield != null) shield.LastHitTick = Tick;
                    if (_world.Bullets.TryGet(hit.AttackerHandle, out var index))
                        authority = _applier.ApplyToShip(hit, index, target, shield);
                    else if (!TryResolveRam(hit, target, shield, out authority)) continue;
                }

                _world.Events.Add(BattleEvent.HitEvent(BattleId, Tick, _world.Events.Count, hit, authority));
            }
            _network?.OutgoingHits.CompleteContacts(Tick);
            MarkTouches();
        }

        // Black hole (docs/combat_simulator/core_weapons.md, "Black hole pull"): a drone, a decoy or an asteroid dies,
        // and the black hole flies on. A drone belongs to the ship rule: the attacker's owner kills it, or sends a
        // Devour record to its owner. A decoy follows the contact rule: its owner kills it at the first copy of the
        // contact it sees, and a local attacker sends the contact to a remote owner. Ships and shields (damage and
        // teleport), bullets (killed by damage) and the parts of a ship take the ordinary path: tail segments
        // (WormTails), repair bots and satellites take the damage only.
        private bool TryDevour(in ContactCandidate hit, out BattleEventAuthority authority)
        {
            authority = BattleEventAuthority.Committed;
            if (!_world.Bullets.TryGet(hit.AttackerHandle, out var index)) return false;
            ref readonly var attacker = ref _world.Bullets[index];
            if (!(attacker.IsBeam ? attacker.BeamDefinition.Payload : attacker.Definition.Payload).Devour) return false;

            switch (hit.TargetHandle.Kind)
            {
                case EntityKind.Asteroid:
                    // Every owner is local in a battle with asteroids.
                    var asteroid = _world.Asteroids.Get(hit.TargetHandle);
                    if (asteroid == null) return false;
                    asteroid.PendingDeath = true;
                    asteroid.DeathEffect = DeathEffect.None;
                    return true;
                case EntityKind.Ship:
                    var target = _world.Ships.Get(hit.TargetHandle);
                    if (target == null || hit.TargetPriority == ShapeHitPriority.Shield) return false;
                    if (target.IsDecoy)
                    {
                        authority = _world.Authority(target.Owner);
                        if (ClaimKill(hit, attacker, target.Owner)) _battle.QueueDeath(target.Id, DeathEffect.None);
                        return true;
                    }
                    if (!target.IsDrone) return false;
                    authority = _world.Authority(attacker.Owner);
                    if (authority != BattleEventAuthority.Committed) return true;
                    if (Setup.IsLocalOwner(target.Owner)) _battle.QueueDeath(target.Id, DeathEffect.None);
                    else
                        _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, attacker.Owner,
                            attacker.DeviceIndex, hit.Target, target.Owner, hit.TargetShapeOrder, HitContactState.Start,
                            HitImpactKind.Energy, 0f, effect: HitEffect.Devour));
                    return true;
                default:
                    return false;
            }
        }

        // The contact rule of Decoys.Resolve: true when this device kills the target.
        private bool ClaimKill(in ContactCandidate hit, in BulletEntity attacker, int targetOwner)
        {
            if (Setup.IsLocalOwner(targetOwner))
                return Setup.IsLocalOwner(attacker.Owner) || _ledger.Record(hit.Attacker, hit.Target, -1);
            if (Setup.IsLocalOwner(attacker.Owner))
                _network?.SendBulletContact(new ResolvedHit(BattleId, Tick, hit.Attacker, attacker.Owner, attacker.DeviceIndex,
                    hit.Target, targetOwner, 0, HitContactState.Start, HitImpactKind.Energy, 0f, targetIsBullet: true,
                    effect: HitEffect.Devour));
            return false;
        }

        // A gravity wave removes a bullet with reason Death (docs/combat_simulator/behaviour_changes.md, "Gravity bomb
        // bullet removal"), so its Destroyed and Detonated triggers run but no Hit trigger. The wave's owner removes
        // its own bullets; for a remote bullet it predicts the removal and sends a stop record with the generator's
        // index, which its owner reads as the same removal.
        private void DestroyByWave(in ContactCandidate hit)
        {
            if (!_world.Bullets.TryGet(hit.TargetHandle, out var index)) return;
            _world.Bullets.MarkRemoval(hit.TargetHandle, RemovalReason.Death);
            var owner = _world.Ships.Get(hit.AttackerHandle)?.Owner ?? -1;
            _network?.ClaimBulletContact(hit.Attacker, owner, hit.AttackerDeviceIndex, _world.Bullets[index],
                HitImpactKind.Stop, 0f);
            _world.Events.Add(BattleEvent.HitEvent(BattleId, Tick, _world.Events.Count, hit,
                _world.Authority(_world.Bullets[index].Owner)));
        }

        // Legacy Ship.OnCollision: every contact of a local attacker counts, with or without damage, also one that a
        // shot beam already hit. A remote attacker's contact counts when its record arrives (stage 10).
        private void MarkContact(in ContactCandidate hit)
        {
            var target = _world.Ships.Get(hit.TargetHandle);
            if (target == null || !target.HasContactStealth || !Setup.IsLocalOwner(target.Owner)) return;

            var owner = _world.Bullets.TryGet(hit.AttackerHandle, out var index)
                ? _world.Bullets[index].Owner
                : _world.Ships.Get(hit.AttackerHandle)?.Owner ?? -1;
            if (Setup.IsLocalOwner(owner)) target.LastContactTick = Tick;
        }

        // Legacy OnCollisionEnter2D and OnCollisionStay2D: a body touch with a ship or a tail segment, of any allegiance,
        // counts in each tick it lasts, also below the ramming damage.
        private void MarkTouches()
        {
            var listens = false;
            for (var i = 0; i < _world.ShipEntryCount && !listens; ++i)
            {
                var ship = _world.GetShipEntry(i);
                listens = ship != null && ship.HasContactStealth && Setup.IsLocalOwner(ship.Owner);
            }
            if (!listens) return;

            for (var i = 0; i < Physics.ContactCount; ++i)
            {
                ref readonly var contact = ref Physics.GetContact(i);
                if (!contact.Touching || !_world.Shapes.TryGet(contact.ShapeA, out var a) ||
                    !_world.Shapes.TryGet(contact.ShapeB, out var b) || a.OwnerId == b.OwnerId) continue;
                // A shield is its own legacy unit: its touches do not reach its ship's collision callbacks.
                if (a.Priority == ShapeHitPriority.Shield || b.Priority == ShapeHitPriority.Shield) continue;
                MarkTouch(a.Owner);
                MarkTouch(b.Owner);
            }
        }

        private void MarkTouch(EntityHandle handle)
        {
            var ship = _world.Ships.Get(handle);
            if (ship != null && ship.HasContactStealth && Setup.IsLocalOwner(ship.Owner)) ship.LastContactTick = Tick;
        }

        // A ship, an asteroid or the island rams, or a ship's point defense or gravity wave hits: the candidate's damage
        // of its type, and its push. Physics already bounced rammed bodies.
        private bool TryResolveRam(in ContactCandidate hit, ShipEntity target, ShieldDevice shield,
            out BattleEventAuthority authority)
        {
            authority = BattleEventAuthority.Committed;
            int owner, deviceIndex;
            HitImpactKind kind;
            Unit credit = null;
            var hostile = true;
            var impulse = Vec2.Zero;
            if (_world.Asteroids.Get(hit.AttackerHandle) is Asteroid rammer)
            {
                owner = rammer.Owner;
                deviceIndex = -1;
                kind = HitImpactKind.Impact;
            }
            else if (_world.Obstacles.Get(hit.AttackerHandle) is Obstacle obstacle)
            {
                // The island rams as an asteroid does.
                owner = obstacle.Owner;
                deviceIndex = -1;
                kind = HitImpactKind.Impact;
            }
            else
            {
                var attacker = _world.Ships.Get(hit.AttackerHandle);
                if (attacker == null) return false;
                owner = attacker.Owner;
                credit = attacker.CreditUnit;
                hostile = Allegiances.IsHostile(attacker.Allegiance, target.Allegiance);
                deviceIndex = hit.AttackerDeviceIndex;
                kind = hit.PointDefense != null ? HitImpactKind.Energy : HitImpactKind.Impact;
                // A gravity wave's push.
                if (shield == null) impulse = hit.Impulse;
            }
            authority = _world.Authority(owner);
            if (authority != BattleEventAuthority.Committed) return true;

            // A remote target's copy takes the same damage and push as a prediction; the push travels in the record.
            _applier.AddPendingDamage(target, shield, hit.DamageType, hit.Damage, false, credit, hostile);
            if (!Setup.IsLocalOwner(target.Owner))
                _network.OutgoingHits.Add(new ResolvedHit(BattleId, Tick, hit.Attacker, owner, deviceIndex, hit.Target,
                    target.Owner, hit.TargetShapeOrder, HitContactState.Start, kind, hit.Damage,
                    damageType: (byte)hit.DamageType, impulse: impulse));
            if (impulse.X != 0f || impulse.Y != 0f) _applier.ApplyPush(target, impulse);
            return true;
        }

        private void ChangeMissileOwner(ref BulletEntity target, in BulletEntity source, ImpactPayload payload)
        {
            if (target.IsBeam || !target.Definition.IsMissile) return;
            target.AllegianceOwner = payload.DriveDronesCrazy ? default(EntityId) : source.SourceShipId;
            target.Allegiance = payload.DriveDronesCrazy ? Allegiance.Undefined : source.Allegiance;
            Physics.SetBulletFilter(target.Body, CollisionFilters.Of(target));
            Physics.SetBulletOwner(target.Body, _world.FindShip(target.SourceShipId)?.Body ?? default);
            target.TargetId = default;
            target.NextSearchTick = Tick + 1;
        }

        // Legacy Asteroid.OnCollision applies the impact's impulse: a projectile's push and Impulse effect, or a gravity
        // wave's push. A beam and a ram push nothing.
        private Vec2 AsteroidImpulse(in ContactCandidate hit, Asteroid asteroid, out float spin)
        {
            spin = 0f;
            if (!_world.Bullets.TryGet(hit.AttackerHandle, out var index)) return hit.Impulse;
            var origin = Physics.GetPosition(asteroid.Body);
            spin = MomentumSpin(hit, origin);
            return ContactImpulse(hit, _world.Bullets[index], origin);
        }

        public void ApplyPush(ShipEntity target, Vec2 impulse, float angularImpulse = 0f) =>
            _applier.ApplyPush(target, impulse, angularImpulse);

        public float MomentumSpin(in ContactCandidate hit, Vec2 origin) => _applier.MomentumSpin(hit, origin);

        // Missed over-time ticks compound; adding their powers would stop a target too soon. Engine inputs between
        // those ticks are not replayed, as with the push-on-arrival rule. One tick uses the same float on both peers.
        internal static void ApplySlowDown(PhysicsWorld physics, ShipEntity target, float power, long ticks = 1)
        {
            var factor = 1f - Math.Min(1f, power / (float)Math.Sqrt(target.Definition.Mass));
            if (ticks != 1) factor = (float)Math.Pow(factor, ticks);
            physics.SetLinearVelocity(target.Body, physics.GetLinearVelocity(target.Body) * factor);
            physics.SetAngularVelocity(target.Body, physics.GetAngularVelocity(target.Body) * factor);
        }

        internal static void ApplyRoll(PhysicsWorld physics, ShipEntity target, float degrees)
        {
            var spin = physics.GetAngularVelocity(target.Body);
            var change = degrees * (float)(Math.PI / 180.0);
            physics.SetAngularVelocity(target.Body, spin + (spin < 0f ? -change : change));
        }

        // Exact landing, with torus wrapping and no free-space search. Hinged tail segments keep their offsets. Only
        // the target's linear velocity clears; its spin and the tail velocities stay unchanged.
        internal static void ApplyTeleport(PhysicsWorld physics, ShipEntity target, float distance)
        {
            if (target.Definition.TeleportImmune) return;
            var position = physics.GetPosition(target.Body);
            var heading = physics.GetRotation(target.Body).Rotate(new Vec2(1f, 0f));
            physics.TeleportGroup(target.Body, position + distance * heading);
            physics.SetLinearVelocity(target.Body, Vec2.Zero);
        }

        // The push of a bullet or beam contact on a target other than a ship (ImpactApplier.ContactImpulse).
        public Vec2 ContactImpulse(in ContactCandidate hit, in BulletEntity bullet, Vec2 origin) =>
            _applier.ContactImpulse(hit, bullet, origin);

        // A removed segment leaves the ramming tracker and the bullet contact ledger.
        public void Forget(EntityId id)
        {
            _ramming.Forget(id);
            _ledger.Forget(id);
        }

        private readonly BattleWorld _world;
        private readonly Battle _battle;
        private readonly WormTails _tails;
        private readonly BulletTriggers _triggers;
        // Null without remote owners.
        private readonly BattleNetwork _network;
        // Shared with the network part, which records the contacts of received hits.
        private readonly BulletContactLedger _ledger;
        private readonly ContactResolver _resolver = new ContactResolver();
        private readonly RammingTracker _ramming = new RammingTracker();
        private readonly BodyContactMemory _bodyContacts = new BodyContactMemory();
        private readonly BeamQueries _beams = new BeamQueries();
        private readonly BeamBolts _bolts = new BeamBolts();
        private readonly PointDefenseQueries _pointDefense = new PointDefenseQueries();
        private readonly GravityWaveQueries _gravityWaves = new GravityWaveQueries();
        private readonly ImpactApplier _applier;
    }
}
