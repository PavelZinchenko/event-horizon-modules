using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Black hole pull (docs/combat_simulator/core_weapons.md, "Black hole pull"), at the start of stage 4: each bullet
    // with a pull field finds the units its contact filter accepts within PullRadius, as the gravity wave query does,
    // and changes their velocity by PullAcceleration x (1 - d / PullRadius) x dt toward its centre. Ships, drones,
    // decoys, asteroids and free bullets; not beams, beam bolts, zones, attached bullets, tail segments, repair bots or
    // satellites. A pulled bullet that does not home turns toward its new velocity. No network records: each peer pulls
    // every unit it simulates.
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
                if (!bullet.IsBeam && bullet.Definition.HasPull && bullet.PendingRemoval == RemovalReason.None)
                    _fields.Add(i);
            }
            if (_fields.Count == 0) return;
            _order.Store = bullets;
            _fields.Sort(_order);

            _turned.Clear();
            for (var f = 0; f < _fields.Count; ++f)
                Pull(battle, _fields[f]);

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

        private void Pull(Battle battle, int index)
        {
            var world = battle.World;
            var bullets = battle.Bullets;
            ref readonly var field = ref bullets[index];
            var definition = field.Definition;
            var center = world.GetBulletPosition(field.Body);
            var radius = definition.PullRadius;
            var filter = world.GetBulletFilter(field.Body);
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
                        definition.FriendlyFire && !source.IsNull && bullet.SourceShipId == source) continue;
                    var velocity = world.GetBulletVelocity(bullet.Body);
                    if (Change(world.Torus, world.GetBulletPosition(bullet.Body), center, radius,
                            definition.PullAcceleration, ref velocity))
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
                        if (ship == null || definition.FriendlyFire && CollisionFilters.IsSource(source, ship)) continue;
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
                if (Change(world.Torus, world.GetPosition(body), center, radius, definition.PullAcceleration, ref linear))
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
