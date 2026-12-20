using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Black hole pull (docs/combat_simulator/core_weapons.md, "Black hole pull"), at the start of stage 4: each bullet
    // or beam with a pull field finds the units its contact filter accepts within the field radius, as the gravity
    // wave query does, and changes their velocity by acceleration x (1 - d / radius) x dt toward its centre. A beam's
    // field sits at its ray end. Ships, drones, decoys, asteroids and free bullets; not beams, beam bolts, zones,
    // attached bullets, tail segments, repair bots or satellites. A pulled bullet that does not home turns toward its
    // new velocity. No network records: each peer pulls every unit it simulates.
    //
    // A bullet has its definition's field and its field triggers. A trigger counts once for Created, once per Cooldown
    // run and once per Hit run (owner only); n fields of one trigger pull as one field with n times the acceleration.
    internal sealed class PullFields
    {
        // Unity's Vector2.normalized returns zero below this length.
        private const float MinDistance = 1e-5f;

        public void Update(Battle battle)
        {
            // Field order by ID: a unit in two fields sums their changes in one order, whatever the storage order.
            _fields.Clear();
            var bullets = battle.Bullets;
            for (var i = 0; i < bullets.Capacity; ++i)
            {
                if (!bullets.IsAlive(i)) continue;
                ref readonly var bullet = ref bullets[i];
                if (bullet.PendingRemoval == RemovalReason.None &&
                    (bullet.IsBeam ? bullet.BeamDefinition.HasFieldTriggers : bullet.Definition.HasPull))
                    _fields.Add(i);
            }
            if (_fields.Count == 0) return;
            _order.Store = bullets;
            _fields.Sort(_order);

            _turned.Clear();
            for (var f = 0; f < _fields.Count; ++f)
            {
                var index = _fields[f];
                ref readonly var field = ref bullets[index];
                if (!field.IsBeam && field.Definition.PullRadius > 0f && field.Definition.PullAcceleration > 0f)
                    Pull(battle, index, field.Definition.PullRadius, field.Definition.PullAcceleration);
                var triggers = field.Triggers;
                for (var t = 0; t < triggers.Count; ++t)
                {
                    var count = Count(bullets[index], triggers[t], t, battle.Tick);
                    if (count > 0 && triggers[t].FieldAcceleration > 0f)
                        Pull(battle, index, triggers[t].FieldRadius, count * triggers[t].FieldAcceleration);
                }
            }

            // A turn moves a bullet pose, which rebuilds the query grid, so the turns follow every query.
            var world = battle.World;
            for (var i = 0; i < _turned.Count; ++i)
            {
                var body = bullets[_turned[i]].Body;
                var velocity = world.GetBulletVelocity(body);
                if (velocity.Length > MinDistance)
                    world.SetBulletPose(body, world.GetBulletPosition(body), (float)Math.Atan2(velocity.Y, velocity.X));
            }
        }

        // The fields of one trigger at stage 4 of this tick.
        internal static int Count(in BulletEntity bullet, BulletTriggerDefinition trigger, int triggerIndex, long tick)
        {
            if (!trigger.IsField) return 0;
            var count = 0L;
            if ((trigger.Conditions & BulletTriggerConditions.Created) != 0) ++count;
            if ((trigger.Conditions & BulletTriggerConditions.Cooldown) != 0) count += trigger.CooldownRuns(bullet.SpawnTick, tick);
            if ((trigger.Conditions & BulletTriggerConditions.Hit) != 0 && bullet.FieldHits != null &&
                triggerIndex < bullet.FieldHits.Length) count += bullet.FieldHits[triggerIndex];
            return (int)Math.Min(count, int.MaxValue);
        }

        private void Pull(Battle battle, int index, float radius, float acceleration)
        {
            var world = battle.World;
            var bullets = battle.Bullets;
            ref readonly var field = ref bullets[index];
            var friendlyFire = field.IsBeam ? field.BeamDefinition.FriendlyFire : field.Definition.FriendlyFire;
            var center = field.IsBeam ? field.BeamEndPoint : world.GetBulletPosition(field.Body);
            var filter = field.IsBeam ? CollisionFilters.Energy(field.Allegiance, friendlyFire) : world.GetBulletFilter(field.Body);
            var source = field.SourceShipId;
            int count;
            while (true)
            {
                count = world.OverlapCircle(center, radius, filter, _hits, out var overflow);
                if (!overflow) break;
                Array.Resize(ref _hits, _hits.Length * 2);
            }

            _units.Clear();
            for (var h = 0; h < count; ++h)
            {
                var target = _hits[h].Target;
                if (target.IsBullet)
                {
                    if (!bullets.TryGetByBody(target.Bullet, out var targetIndex) || targetIndex == index) continue;
                    ref readonly var bullet = ref bullets[targetIndex];
                    // The contact rules of BulletStore.CollectHits: friendly fire spares the bullets of the own ship.
                    if (bullet.IsBeam || bullet.Definition.IsBeamBolt || bullet.Definition.IsZone ||
                        bullet.PendingRemoval != RemovalReason.None || !world.GetBulletParent(bullet.Body).IsNull ||
                        friendlyFire && !source.IsNull && bullet.SourceShipId == source) continue;
                    var velocity = world.GetBulletVelocity(bullet.Body);
                    if (Change(world.Torus, world.GetBulletPosition(bullet.Body), center, radius, acceleration,
                            ref velocity))
                    {
                        world.SetBulletVelocity(bullet.Body, velocity);
                        if (!bullet.Definition.IsHoming && !_turned.Contains(targetIndex)) _turned.Add(targetIndex);
                    }
                    continue;
                }

                // A shield and the hull parts of one unit pull it once.
                if (!battle.Shapes.TryGet(target.Shape, out var shape) || !_units.Add(shape.OwnerId)) continue;
                BodyId body;
                switch (shape.Owner.Kind)
                {
                    case EntityKind.Ship:
                        var ship = battle.FindShip(shape.OwnerId);
                        if (ship == null || friendlyFire && CollisionFilters.IsSource(source, ship)) continue;
                        body = ship.Body;
                        break;
                    case EntityKind.Asteroid:
                        var asteroid = battle.Asteroids.Get(shape.Owner);
                        if (asteroid == null) continue;
                        body = asteroid.Body;
                        break;
                    default:
                        continue;
                }

                var linear = world.GetLinearVelocity(body);
                if (Change(world.Torus, world.GetPosition(body), center, radius, acceleration, ref linear))
                    world.SetLinearVelocity(body, linear);
            }
        }

        // Rule 2: zero at the radius and beyond, and at the centre, where the direction is unknown.
        internal static bool Change(Torus torus, Vec2 position, Vec2 center, float radius, float acceleration,
            ref Vec2 velocity)
        {
            var delta = torus.Delta(position, center);
            var distance = delta.Length;
            if (!(distance < radius) || distance < MinDistance) return false;
            velocity += acceleration * (1f - distance / radius) * Battle.TickDuration / distance * delta;
            return true;
        }

        // A comparer instance, not a lambda: a closure over the store would allocate at every tick.
        private sealed class IdOrder : IComparer<int>
        {
            public BulletStore Store;
            public int Compare(int a, int b) => Store[a].Id.CompareTo(Store[b].Id);
        }

        private OverlapHit[] _hits = new OverlapHit[32];
        private readonly IdOrder _order = new IdOrder();
        private readonly List<int> _fields = new List<int>();
        private readonly List<int> _turned = new List<int>();
        private readonly HashSet<EntityId> _units = new HashSet<EntityId>();
    }
}
