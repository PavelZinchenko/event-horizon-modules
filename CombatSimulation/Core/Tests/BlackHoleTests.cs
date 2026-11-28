using System;
using System.Collections.Generic;
using CombatSimulation.Modes;
using CombatSimulation.Physics;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // Black hole pull field (TODO/black_hole.md, step 6f-a, rules 1-8).
    public class BlackHoleTests
    {
        private const float Tolerance = 1e-4f;
        private static readonly Vec2 Center = new Vec2(50f, 50f);
        private static readonly Vec2 Away = new Vec2(150f, 150f);

        // The built-in black hole (ammunition 146): size 4, 10 s; field radius 30, power 100.
        private static BulletDefinition BlackHole(bool friendlyFire = false) => new BulletDefinition(2f, 0f, 0f, 0f,
            lifetime: 10f, impact: BulletImpact.AllTargets, friendlyFire: friendlyFire, pullRadius: 30f,
            pullAcceleration: 100f);

        private static readonly BulletDefinition Torpedo = new BulletDefinition(0.2f, 15f, 30f, 8f, hitPoints: 2f);

        // The change in one tick of a unit at distance d: 100 x (1 - d / 30) x 0.02.
        private static float Change(float distance) => 100f * (1f - distance / 30f) * Battle.TickDuration;

        private static Driver Duel(ShipDefinition enemy = null, Vec2? enemyAt = null, IReadOnlyList<AsteroidSetup> asteroids = null)
        {
            var driver = new Driver(new BattleSetup(new BattleId(1), 7, new List<UnitSetup>
            {
                new UnitSetup(new UnitId(1), 0, Fixtures.Ship),
                new UnitSetup(new UnitId(101), 1, enemy ?? Fixtures.Ship),
            }, rules: RosterRules.Default, asteroids: asteroids));
            driver.Deploy(1);
            driver.Deploy(101);
            driver.Step();
            driver.Place(1, Away, Vec2.Zero);
            driver.Place(101, enemyAt ?? Away, Vec2.Zero);
            return driver;
        }

        private static void Pull(Driver driver) => new PullFields().Update(driver.Battle);

        private static Vec2 Velocity(Driver driver, uint rosterId) =>
            driver.Battle.World.GetLinearVelocity(driver.Ship(rosterId).Body);

        private static ref BulletEntity Bullet(Driver driver, EntityId id)
        {
            var bullets = driver.Battle.Bullets;
            for (var i = 0; i < bullets.Capacity; ++i)
                if (bullets.IsAlive(i) && bullets[i].Id == id) return ref bullets[i];
            throw new InvalidOperationException($"No bullet {id}.");
        }

        private static void AreNear(Vec2 expected, Vec2 actual)
        {
            Assert.AreEqual(expected.X, actual.X, Tolerance);
            Assert.AreEqual(expected.Y, actual.Y, Tolerance);
        }

        [Test]
        public void DefinitionValidatesThePull()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, pullRadius: -1f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, pullRadius: float.PositiveInfinity));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, pullRadius: 1f, pullAcceleration: float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, pullRadius: 1f, pullAcceleration: -1f));
            Assert.IsFalse(new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, pullRadius: 1f).HasPull);
            Assert.IsTrue(BlackHole().HasPull);
            Assert.IsTrue(BlackHole().WithCharge(0.5f).HasPull);
            Assert.AreEqual(30f, BlackHole().WithCharge(0.5f).PullRadius);
        }

        // Rules 1 and 2: an acceleration toward the centre, linear in the distance, the same for a mass of 1 and 4.
        [TestCase(1f)]
        [TestCase(4f)]
        public void APullDoesNotDependOnMass(float mass)
        {
            var driver = Duel(Fixtures.ShipWith(mass: mass), new Vec2(60f, 50f));
            AddBullet(driver, 20001, Center, 0, BlackHole());
            Pull(driver);

            AreNear(new Vec2(-Change(10f), 0f), Velocity(driver, 101));
        }

        // Stage 4 pulls before the step, so the pulled velocity moves the ship in the same tick.
        [Test]
        public void AStepPullsTheShip()
        {
            var driver = Duel(enemyAt: new Vec2(50f, 65f));
            AddBullet(driver, 20001, Center, 0, BlackHole());
            driver.Step();

            AreNear(new Vec2(0f, -Change(15f)), Velocity(driver, 101));
            Assert.AreEqual(65f - Change(15f) * Battle.TickDuration, driver.Battle.World.GetPosition(driver.Ship(101).Body).Y,
                Tolerance);
        }

        // Rule 2: zero at the radius and beyond, though the hull still overlaps the circle.
        [TestCase(30f)]
        [TestCase(30.5f)]
        public void NoPullAtTheRadius(float distance)
        {
            var driver = Duel(enemyAt: new Vec2(50f + distance, 50f));
            AddBullet(driver, 20001, Center, 0, BlackHole());
            Pull(driver);

            AreNear(Vec2.Zero, Velocity(driver, 101));
        }

        // Rule 5: the contact filter. A friend is not pulled; with friendly fire it is, except the firing ship.
        [TestCase(false, false, false)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        public void FriendlyFirePullsFriendsButNotTheSource(bool friendlyFire, bool fromShip, bool pulled)
        {
            var driver = Duel(enemyAt: new Vec2(60f, 50f));
            driver.Place(1, new Vec2(40f, 50f), Vec2.Zero);
            AddBullet(driver, 20001, Center, 0, BlackHole(friendlyFire), fromShip ? driver.Entity(1) : default);
            Pull(driver);

            AreNear(pulled ? new Vec2(Change(10f), 0f) : Vec2.Zero, Velocity(driver, 1));
            AreNear(new Vec2(-Change(10f), 0f), Velocity(driver, 101));
        }

        [Test]
        public void AnAsteroidIsPulled()
        {
            var driver = Duel(asteroids: new[] { new AsteroidSetup(new Vec2(50f, 30f), Vec2.Zero, 4f, 80f, 1600f, 1f) });
            var asteroid = driver.Battle.Asteroids.Items[0].Body;
            driver.Battle.World.SetPose(asteroid, new Vec2(50f, 30f), 0f);
            driver.Battle.World.SetLinearVelocity(asteroid, Vec2.Zero);
            AddBullet(driver, 20001, Center, 0, BlackHole());
            Pull(driver);

            AreNear(new Vec2(0f, Change(20f)), driver.Battle.World.GetLinearVelocity(asteroid));
        }

        // Rules 5 and 7: a hostile missile is pulled and turns toward its velocity; an energy bolt passes the filter
        // of no energy bullet, so it is not pulled.
        [Test]
        public void AHostileMissileIsPulledAndTurns()
        {
            var driver = Duel();
            var torpedo = AddBullet(driver, 20002, new Vec2(60f, 50f), 1, Torpedo, velocity: new Vec2(0f, 10f));
            var bolt = AddBullet(driver, 20003, new Vec2(40f, 50f), 1, Fixtures.Bolt, velocity: new Vec2(0f, 10f));
            AddBullet(driver, 20001, Center, 0, BlackHole());
            Pull(driver);

            var world = driver.Battle.World;
            var velocity = new Vec2(-Change(10f), 10f);
            AreNear(velocity, world.GetBulletVelocity(Bullet(driver, torpedo).Body));
            Assert.AreEqual((float)Math.Atan2(velocity.Y, velocity.X), world.GetBulletRotation(Bullet(driver, torpedo).Body).Angle,
                Tolerance);
            AreNear(new Vec2(0f, 10f), world.GetBulletVelocity(Bullet(driver, bolt).Body));
        }

        // Rules 6 and 7: an attached bullet follows its parent; a homing bullet keeps its heading for its steering.
        [Test]
        public void AnAttachedMissileIsNotPulledAndAHomingOneDoesNotTurn()
        {
            var driver = Duel();
            var attached = AddBullet(driver, 20002, new Vec2(60f, 50f), 1, Torpedo, velocity: new Vec2(0f, 10f));
            var world = driver.Battle.World;
            world.AttachBullet(Bullet(driver, attached).Body, driver.Ship(101).Body);
            var riding = world.GetBulletVelocity(Bullet(driver, attached).Body);
            var homing = AddBullet(driver, 20003, new Vec2(40f, 50f), 1, Fixtures.Missile, velocity: new Vec2(0f, 10f),
                angle: 1f);
            AddBullet(driver, 20001, Center, 0, BlackHole());
            Pull(driver);

            AreNear(riding, world.GetBulletVelocity(Bullet(driver, attached).Body));
            AreNear(new Vec2(Change(10f), 10f), world.GetBulletVelocity(Bullet(driver, homing).Body));
            Assert.AreEqual(1f, world.GetBulletRotation(Bullet(driver, homing).Body).Angle, Tolerance);
        }

        // Two fields add their changes; a field that leaves this tick pulls no more.
        [Test]
        public void FieldsAddUpAndARemovedFieldStops()
        {
            var driver = Duel(enemyAt: new Vec2(60f, 50f));
            AddBullet(driver, 20001, Center, 0, BlackHole());
            var second = AddBullet(driver, 20002, new Vec2(70f, 50f), 0, BlackHole());
            Pull(driver);
            AreNear(Vec2.Zero, Velocity(driver, 101));

            Bullet(driver, second).PendingRemoval = RemovalReason.Death;
            Pull(driver);
            AreNear(new Vec2(-Change(10f), 0f), Velocity(driver, 101));
        }

        private static EntityId AddBullet(Driver driver, ulong id, Vec2 position, int side, BulletDefinition definition,
            EntityId ship = default, Vec2 velocity = default, float angle = 0f)
        {
            var bullets = driver.Battle.Bullets;
            var index = bullets.Allocate();
            ref var bullet = ref bullets[index];
            bullet.Id = new EntityId(id);
            bullet.Side = side;
            bullet.Allegiance = Allegiances.OfSide(side);
            bullet.Definition = definition;
            bullet.HitPoints = definition.HitPoints;
            bullet.ShipId = ship;
            bullet.ParentId = ship;
            bullet.ExpiryTick = 100000;
            if (!driver.Battle.TryRegister(bullet.Id, bullets.GetHandle(index)))
                throw new InvalidOperationException("Duplicate test projectile.");
            var body = driver.Battle.World.CreateBullet(new BulletDef
            {
                Position = position,
                Angle = angle,
                LinearVelocity = velocity,
                Filter = CollisionFilters.Bullet(definition, Allegiances.OfSide(side)),
                PassThrough = true,
            }, new Circle(Vec2.Zero, definition.Radius));
            bullets.SetBody(index, body);
            return bullet.Id;
        }
    }
}
