using System;
using System.Collections.Generic;
using CombatSimulation.Physics;
using GameDiagnostics;
using Utilites;

namespace CombatSimulation.Core
{
    // Query at stage 6, collect at stage 8, then publish the first accepted contact at stage 9.
    internal sealed class BeamQueries
    {
        public int ExhaustedRayCount { get; private set; }

        public void Run(Battle battle)
        {
            _candidates.Clear();
            var bullets = battle.Bullets;
            var world = battle.World;
            for (var i = 0; i < bullets.Capacity; ++i)
            {
                if (!bullets.IsAlive(i)) continue;
                ref var beam = ref bullets[i];
                if (!beam.IsBeam || beam.PendingRemoval != RemovalReason.None) continue;
                var ship = battle.FindShip(beam.ParentId);
                if (ship == null) continue;

                var definition = beam.BeamDefinition;
                var carrier = battle.CarrierBody(ship, definition.BarrelIndex);
                beam.BeamOrigin = Muzzle(battle, ship, definition.BarrelIndex);
                beam.BeamAngle = Aim(battle, beam, world.GetAngle(carrier) + ship.GetBarrel(definition.BarrelIndex).Angle);
                var direction = new Vec2((float)Math.Cos(beam.BeamAngle), (float)Math.Sin(beam.BeamAngle));
                // Match PhysicsWorld's torus ray-length cap, including the no-hit endpoint.
                var range = Math.Min(definition.Range, Math.Min(world.Torus.Width, world.Torus.Height));
                var translation = range * direction;
                beam.BeamEndPoint = world.Torus.Wrap(beam.BeamOrigin + translation);
                // A tick without a contact ends the ramp (legacy RayCastCollider clears ActiveCollision).
                if (beam.TargetId.IsNull) beam.RampTargetId = default;
                beam.TargetId = default;
                var payload = definition.Payload;
                var scale = definition.Impact == BulletImpact.OverTime ? Battle.TickDuration : 1f;
                var count = world.RayCast(beam.BeamOrigin, translation, CollisionFilters.Energy(beam.Allegiance, definition.FriendlyFire),
                    ship.Body, true, _hits, out beam.RayOverflow);

                // Source exclusions must not hide the first valid target beyond the fixed ray buffer.
                while (definition.FriendlyFire && beam.RayOverflow)
                {
                    Array.Resize(ref _hits, _hits.Length * 2);
                    count = world.RayCast(beam.BeamOrigin, translation,
                        CollisionFilters.Energy(beam.Allegiance, true), ship.Body, true, _hits, out beam.RayOverflow);
                }
                for (var h = 0; h < count; ++h)
                {
                    ref readonly var hit = ref _hits[h];
                    var candidate = new ContactCandidate
                    {
                        Time = 0f,
                        Kind = ContactKind.Hit,
                        Source = ContactSource.Ray,
                        Attacker = beam.Id,
                        AttackerHandle = bullets.GetHandle(i),
                        RayFraction = hit.Fraction,
                        AttackerPassThrough = false,
                        OncePerTargetEntity = true,
                        Damage = payload.EntryDamage(scale, 1f),
                        DamageType = payload.PrimaryDamageType,
                        Falloff = 1f,
                        Point = hit.Point,
                    };

                    Allegiance targetAllegiance;
                    Vec2 targetPosition;
                    float targetScale;
                    var devouredHitPoints = 0f;
                    if (hit.Target.IsBullet)
                    {
                        if (!bullets.TryGetByBody(hit.Target.Bullet, out var targetIndex)) continue;
                        ref readonly var target = ref bullets[targetIndex];
                        if (!target.Definition.IsMissile || definition.FriendlyFire &&
                            !beam.SourceShipId.IsNull && target.SourceShipId == beam.SourceShipId) continue;
                        targetAllegiance = target.Definition.FriendlyFire ? Allegiance.Neutral : target.Allegiance;
                        candidate.Target = target.Id;
                        candidate.TargetHandle = bullets.GetHandle(targetIndex);
                        candidate.TargetPriority = ShapeHitPriority.Hull;
                        candidate.TargetHitPoints = target.HitPoints;
                        targetPosition = world.GetBulletPosition(target.Body);
                        targetScale = target.Scale;
                        // A black hole kills a missile with its full hit points (BulletStore.CollectHits).
                        if (payload.Devour) devouredHitPoints = target.Definition.HitPoints;
                    }
                    else
                    {
                        if (!battle.Shapes.TryGet(hit.Target.Shape, out var target)) continue;
                        var targetShip = battle.FindShip(target.OwnerId);
                        var segment = targetShip == null ? battle.FindSegment(target.OwnerId) : null;
                        var bot = battle.FindRepairBot(target.OwnerId);
                        var satellite = battle.SatelliteStore.Get(target.Owner);
                        var asteroid = battle.Asteroids.Get(target.Owner);
                        if (targetShip == null && segment == null && bot == null && satellite == null && asteroid == null) continue;
                        if (definition.FriendlyFire && (CollisionFilters.IsSource(beam.SourceShipId, targetShip, segment) ||
                            bot?.ShipId == beam.SourceShipId || satellite?.Ship.Id == beam.SourceShipId)) continue;
                        targetAllegiance = targetShip?.Allegiance ?? segment?.Allegiance ?? bot?.Allegiance ??
                            satellite?.Allegiance ?? asteroid.Allegiance;
                        candidate.Target = target.OwnerId;
                        candidate.TargetHandle = target.Owner;
                        candidate.TargetPriority = target.Priority;
                        candidate.TargetShapeOrder = target.Order;
                        targetPosition = world.GetPosition(targetShip?.Body ?? segment?.Body ?? bot?.Body ??
                            satellite?.Body ?? asteroid.Body);
                        targetScale = targetShip?.Definition.Scale ?? segment?.Scale ?? bot?.Scale ?? satellite?.Scale ??
                            asteroid.Scale;
                    }
                    // Falloff around the beam origin (BeamDefinition.Scale).
                    if (payload.HasFalloff)
                    {
                        candidate.Falloff = definition.Falloff(world.Torus.Delta(beam.BeamOrigin, targetPosition).Length,
                            targetScale);
                        candidate.Damage = payload.EntryDamage(scale, candidate.Falloff);
                    }
                    // Legacy ImpulseAction reads the beam's world velocity: its carrier's.
                    if (payload.HasMomentum && definition.Impact != BulletImpact.OverTime)
                        BulletStore.AddMomentum(ref candidate, payload, world.GetLinearVelocity(carrier));
                    // Legacy ProgressiveDamageAction: the ramp grows while the first body stays the same; a new first
                    // body starts at 0. Any target takes it, as damage of the beam's type.
                    if (payload.HasRamp)
                        candidate.Damage += payload.RampTick(candidate.Target == beam.RampTargetId ? battle.Tick - beam.RampTick : 0);
                    if (Allegiances.IsHostile(beam.Allegiance, targetAllegiance))
                        candidate.Damage += payload.RepairDamage(scale);
                    if (devouredHitPoints > candidate.Damage) candidate.Damage = devouredHitPoints;
                    if (beam.BeamHitTargets != null && beam.BeamHitTargets.Contains(candidate.Target))
                        candidate.Damage = 0f;
                    _candidates.Add(candidate);
                }
            }
        }

        // The snapshot's beam (stage 14). The ray was cast at stage 6, on the poses at the start of the step; the
        // snapshot shows the ships after the physics step. The drawn beam starts at the muzzle after the step, so it
        // stays on the barrel. A hit keeps its point; a ray without a hit moves with the muzzle and keeps its length
        // and angle. Hits and damage use the ray as cast.
        internal static void Drawn(Battle battle, in BulletEntity beam, out Vec2 origin, out Vec2 end)
        {
            origin = beam.BeamOrigin;
            end = beam.BeamEndPoint;
            var ship = battle.FindShip(beam.ParentId);
            if (ship == null) return;

            var torus = battle.World.Torus;
            var muzzle = Muzzle(battle, ship, beam.BeamDefinition.BarrelIndex);
            if (beam.TargetId.IsNull)
                end = torus.Wrap(muzzle + torus.Delta(origin, end));
            origin = muzzle;
        }

        // The barrel's muzzle on its carrier (the hull or the barrel's satellite), at the carrier's current pose.
        private static Vec2 Muzzle(Battle battle, ShipEntity ship, int barrelIndex)
        {
            var world = battle.World;
            var barrel = ship.Definition.Barrels[barrelIndex];
            var carrier = battle.CarrierBody(ship, barrelIndex);
            return world.Torus.Wrap(world.GetPosition(carrier) +
                world.GetRotation(carrier).Rotate(barrel.PositionAt(ship.GetBarrel(barrelIndex).Angle)));
        }

        // Legacy LookAtTargetController: a tracking beam points at the centre of the target it touched in the previous
        // tick, at most TrackingAngle from the barrel; without one it turns by up to the full spread either way. Legacy
        // BeamController: up to half the spread either way. The draw is counter-based on the beam ID, so a remote copy
        // draws the same angle; no spread draws nothing.
        private static float Aim(Battle battle, in BulletEntity beam, float barrelAngle)
        {
            var definition = beam.BeamDefinition;
            if (definition.TrackingAngle > 0f && TryGetTargetPosition(battle, beam.TargetId, out var target))
            {
                var delta = battle.World.Torus.Delta(beam.BeamOrigin, target);
                if (delta.X != 0f || delta.Y != 0f)
                {
                    var turn = Battle.WrapAngle((float)Math.Atan2(delta.Y, delta.X) - barrelAngle);
                    return barrelAngle + Math.Max(-definition.TrackingAngle, Math.Min(definition.TrackingAngle, turn));
                }
            }

            if (definition.Spread <= 0f) return barrelAngle;
            var random = CounterRandom.Create(battle.Setup.MatchSeed, beam.Id, battle.Tick, RandomPurpose.BeamJitter);
            var draw = random.NextFloat();
            return definition.TrackingAngle > 0f
                ? barrelAngle + (2f * draw - 1f) * definition.Spread
                : barrelAngle + (draw - 0.5f) * definition.Spread;
        }

        // Legacy Body.WorldPosition of the touched unit: a ship, a tail segment, a satellite or a missile.
        private static bool TryGetTargetPosition(Battle battle, EntityId id, out Vec2 position)
        {
            position = Vec2.Zero;
            if (id.IsNull) return false;
            var ship = battle.FindShip(id);
            if (ship != null)
            {
                position = battle.World.GetPosition(ship.Body);
                return true;
            }
            var bot = battle.FindRepairBot(id);
            if (bot != null)
            {
                position = battle.World.GetPosition(bot.Body);
                return true;
            }
            var segment = battle.FindSegment(id);
            if (segment != null)
            {
                position = battle.World.GetPosition(segment.Body);
                return true;
            }
            var asteroid = battle.FindAsteroid(id);
            if (asteroid != null)
            {
                position = battle.World.GetPosition(asteroid.Body);
                return true;
            }
            var satellite = battle.FindSatellite(id);
            if (satellite != null)
            {
                position = battle.World.GetPosition(satellite.Body);
                return true;
            }
            if (!battle.TryGetBullet(id, out var index)) return false;
            position = battle.World.GetBulletPosition(battle.Bullets[index].Body);
            return true;
        }

        public void Collect(ContactResolver contacts)
        {
            for (var i = 0; i < _candidates.Count; ++i) contacts.Add(_candidates[i]);
        }

        public void Complete(Battle battle, ContactResolver contacts)
        {
            var bullets = battle.Bullets;
            foreach (ref readonly var hit in contacts.Accepted)
            {
                if (hit.Source != ContactSource.Ray || hit.Kind != ContactKind.Hit ||
                    !bullets.TryGet(hit.AttackerHandle, out var index)) continue;
                ref var beam = ref bullets[index];
                if (!beam.IsBeam) continue;
                beam.TargetId = hit.Target;
                beam.BeamEndPoint = hit.Point;
                if (beam.RampTargetId != hit.Target)
                {
                    beam.RampTargetId = hit.Target;
                    beam.RampTick = battle.Tick;
                }
            }

            for (var i = 0; i < bullets.Capacity; ++i)
            {
                if (!bullets.IsAlive(i)) continue;
                ref readonly var beam = ref bullets[i];
                if (!beam.IsBeam || beam.PendingRemoval != RemovalReason.None ||
                    !beam.RayOverflow || !beam.TargetId.IsNull) continue;
                ++ExhaustedRayCount;
                Trace.LogWarning($"Battle {battle.BattleId}, tick {battle.Tick}: beam {beam.Id} exhausted its ray buffer.");
            }
        }

        private RayHit[] _hits = new RayHit[8];
        private readonly List<ContactCandidate> _candidates = new List<ContactCandidate>(32);
    }
}
