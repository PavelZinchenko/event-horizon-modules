using System;
using System.Collections.Generic;
using System.Linq;
using CombatSimulation.Physics;
using NUnit.Framework;
using Utilites;

namespace CombatSimulation.Core.Tests
{
    // Parametric bullets (legacy ParametricController; docs/combat_simulator/core_weapons.md, "Parametric bullets").
    // The duel's shooter sits at (50, 50) facing +x; its muzzle is at (51, 50) and its first shot is at tick 2.
    public class ParametricTests
    {
        private const float Tolerance = 1e-3f;
        private const long FirstShot = 2;
        private const float Dt = Battle.TickDuration;

        // The spawn tick takes the path at t = 0 (legacy BulletFactory runs the controller at creation); each later
        // tick moves the bullet to the next pose by its velocity.
        [Test]
        public void APathStartsInItsSpawnTickAndMovesByVelocity()
        {
            var path = new TestPath(t => Sample(x: 2f + 10f * t));
            var driver = Shooter(Bullet(path));

            var spawn = StepToBullet(driver);
            Assert.AreEqual(53f, spawn.Position.X, Tolerance);
            Assert.AreEqual(50f, spawn.Position.Y, Tolerance);
            Assert.AreEqual(0f, spawn.LinearVelocity.Length, Tolerance);

            driver.Step();
            var next = Single(driver);
            Assert.AreEqual(53f + 10f * Dt, next.Position.X, Tolerance);
            Assert.AreEqual(10f, next.LinearVelocity.X, Tolerance);
            Assert.That(path.Times, Is.EqualTo(new[] { 0f, Dt }).Within(1e-6f));
        }

        // The anchor is the launch pose: the offset turns with the heading, the angle adds to it, and the ship's
        // velocity is not inherited (legacy ParametricController cancels it).
        [Test]
        public void AnchorIsTheLaunchPoseWithoutTheShipVelocity()
        {
            var path = new TestPath(t => Sample(x: 2f, angle: 0.5f + t));
            var bullet = Bullet(path, parentVelocityEffect: 1f);
            var driver = Shooter(bullet);
            driver.Place(1, new Vec2(50f, 50f), new Vec2(0f, 8f), (float)(Math.PI / 2));

            var spawn = StepToBullet(driver);
            var muzzle = spawn.Position - new Vec2(0f, 2f);
            Assert.AreEqual(50f, muzzle.X, Tolerance);
            Assert.AreEqual((float)(Math.PI / 2) + 0.5f, spawn.Angle, Tolerance);
            Assert.AreEqual(0f, spawn.LinearVelocity.Length, Tolerance);

            driver.Step(5);
            var later = Single(driver);
            Assert.AreEqual(spawn.Position.X, later.Position.X, Tolerance);
            Assert.AreEqual(spawn.Position.Y, later.Position.Y, Tolerance);
            Assert.AreEqual((float)(Math.PI / 2) + 0.5f + 5f * Dt, later.Angle, Tolerance);
        }

        // Approved change (D1): physics sweeps the path, so a jump through a ship hits it.
        [Test]
        public void TheSweepHitsATargetBetweenTwoPoses()
        {
            var path = new TestPath(t => Sample(x: t < 0.01f ? 0f : 20f));
            var driver = Shooter(Bullet(path), Target);
            driver.Place(101, new Vec2(61.5f, 50f), Vec2.Zero);

            var events = driver.StepCollecting(4); // ticks 1-4
            var hit = events.Single(e => e.Kind == BattleEventKind.Hit);
            Assert.AreEqual(FirstShot + 1, hit.Tick);
            Assert.AreEqual(driver.Entity(101), hit.EntityId);
            Assert.AreEqual(990f, driver.Ship(101).Armor.Value, Tolerance);
        }

        // Approved change (D1): Push reads the path velocity (legacy: 0).
        [Test]
        public void PushFollowsThePathVelocity()
        {
            var path = new TestPath(t => Sample(x: 10f * t));
            var driver = Shooter(Bullet(path, push: 1f), Target);
            driver.Place(101, new Vec2(53f, 50f), Vec2.Zero);

            var events = driver.StepCollecting(10);
            Assert.AreEqual(1, events.Count(e => e.Kind == BattleEventKind.Hit));
            Assert.Greater(driver.Battle.World.GetLinearVelocity(driver.Ship(101).Body).X, 5f);
        }

        // Approved change (D6): the recoil is the core's usual one, from the bullet's speed and the inherited share.
        [Test]
        public void RecoilUsesTheBulletSpeed()
        {
            var bullet = Bullet(new TestPath(t => Sample()), speed: 10f, recoil: 1f);
            var driver = Shooter(bullet);
            var spawn = StepToBullet(driver);
            Assert.AreEqual(0f, spawn.LinearVelocity.Length, Tolerance);
            Assert.AreEqual(-10f, driver.Battle.World.GetLinearVelocity(driver.Ship(1).Body).X, 0.5f);
        }

        // The size scales the circle; a negative size mirrors the bullet and keeps the radius.
        [Test]
        public void SizeScalesTheCircle()
        {
            var path = new TestPath(t => Sample(size: t < 0.03f ? 2f : -1f));
            var driver = Shooter(Bullet(path));
            var spawn = StepToBullet(driver);
            Assert.AreEqual(2f, spawn.SizeFactor);
            Assert.AreEqual(0.5f, Radius(driver), 1e-6f);

            driver.Step(2);
            Assert.AreEqual(-1f, Single(driver).SizeFactor);
            Assert.AreEqual(0.25f, Radius(driver), 1e-6f);
        }

        // Approved change (D8): a size of 0 or not finite takes no contacts and shows size 0 until the size returns.
        [TestCase(0f)]
        [TestCase(float.NaN)]
        public void ASizeOfZeroTakesNoContacts(float hidden)
        {
            // The bullet sits at (53, 50), inside the target's hull.
            var path = new TestPath(t => Sample(x: 2f, size: t < 0.05f ? hidden : 1f));
            var driver = Shooter(Bullet(path, impact: BulletImpact.OverTime), Target);
            driver.Place(101, new Vec2(54f, 50f), Vec2.Zero);

            var hits = new List<long>();
            var factors = new List<float>();
            for (var tick = 1; tick <= 6; ++tick)
            {
                hits.AddRange(driver.StepCollecting().Where(e => e.Kind == BattleEventKind.Hit).Select(e => e.Tick));
                var bullets = driver.Battle.Snapshot.Bullets.ToArray();
                if (bullets.Length > 0) factors.Add(bullets.Single().SizeFactor);
            }

            Assert.That(factors, Is.EqualTo(new[] { 0f, 0f, 0f, 1f, 1f }));
            Assert.AreEqual(FirstShot + 3, hits.Min());
        }

        // Approved change (D8): an offset or angle that is not finite keeps the last value.
        [Test]
        public void AValueThatIsNotFiniteKeepsTheLastOne()
        {
            var path = new TestPath(t => t < 0.03f ? Sample(x: 1f + 10f * t, angle: 0.25f) : Sample(x: float.NaN, angle: float.PositiveInfinity));
            var driver = Shooter(Bullet(path));
            StepToBullet(driver);
            driver.Step(4);
            var bullet = Single(driver);
            Assert.AreEqual(52f + 10f * Dt, bullet.Position.X, Tolerance);
            Assert.AreEqual(0.25f, bullet.Angle, Tolerance);
            Assert.AreEqual(0f, bullet.LinearVelocity.Length, Tolerance);
        }

        // Approved D2 and D3: RANDOM_ONCE has one seed per bullet; RANDOM draws per bullet and tick. Both come from the
        // match seed, so two devices agree.
        [Test]
        public void RandomValuesComeFromTheMatchSeed()
        {
            var first = Track(7);
            var again = Track(7);
            var other = Track(8);

            Assert.That(again, Is.EqualTo(first));
            Assert.AreNotEqual(first[0].X, other[0].X);
            Assert.That(first.Select(p => p.X - first[0].X), Is.All.EqualTo(0f).Within(Tolerance));
            Assert.Greater(first.Select(p => p.Y).Distinct().Count(), 3);
        }

        // Approved D4: a beam without a speed takes its ray from Length(t) from its spawn tick.
        [Test]
        public void ABeamWithoutSpeedTakesItsRayFromThePath()
        {
            var path = new TestPath(t => Sample(length: 3f + 10f * t));
            var bullet = Bullet(path, beamLength: 1f);
            Assert.IsTrue(bullet.IsBeamBolt);
            Assert.IsFalse(bullet.HasGrowth);
            var driver = Shooter(bullet);

            var spawn = StepToBullet(driver);
            Assert.IsTrue(spawn.HasRay);
            Assert.AreEqual(3f, RayLength(driver, spawn), Tolerance);
            driver.Step();
            Assert.AreEqual(3.2f, RayLength(driver, Single(driver)), Tolerance);
        }

        // Approved D4: a beam with a speed grows and launches as any bolt; from the next tick the path moves it (here it
        // stays), and its ray is Length(t), cut to the remaining lifetime x speed at the end.
        [Test]
        public void ABeamWithASpeedGrowsThenFollowsItsPath()
        {
            var path = new TestPath(t => Sample(length: 5f));
            var bolt = new BulletDefinition(0.25f, 100f, 40f, 10f, beamLength: 6f, path: path);
            var driver = Shooter(bolt);
            driver.StepUntil(FirstShot);

            var lengths = new List<float>();
            var speeds = new List<float>();
            var positions = new List<float>();
            for (var tick = FirstShot; tick <= FirstShot + 24; ++tick)
            {
                driver.Step();
                var bullets = driver.Battle.Snapshot.Bullets.ToArray();
                if (bullets.Length == 0) break;
                lengths.Add(RayLength(driver, bullets.Single()));
                speeds.Add(bullets.Single().LinearVelocity.X);
                positions.Add(bullets.Single().Position.X);
            }

            // Spawn tick 2, growth 3 ticks, launch at tick 5, path from tick 6; lifetime left x speed is 4 at tick 24.
            var expected = new List<float> { 0f, 2f, 4f, 6f };
            expected.AddRange(Enumerable.Repeat(5f, 18)); // ticks 6-23
            expected.Add(4f);
            Assert.That(lengths, Is.EqualTo(expected).Within(Tolerance));
            Assert.That(speeds.Take(3), Is.All.EqualTo(0f));
            Assert.AreEqual(100f, speeds[3], Tolerance);
            Assert.That(speeds.Skip(4), Is.All.EqualTo(0f).Within(Tolerance));
            Assert.That(positions.Skip(3), Is.All.EqualTo(53f).Within(Tolerance));
        }

        // Approved D5: an attached bullet moves its local pose on the ship; the sweep gives its velocity.
        [Test]
        public void AnAttachedBulletOrbitsItsShip()
        {
            var path = new TestPath(t => Sample(x: 2f * (float)Math.Cos(10f * t), y: 2f * (float)Math.Sin(10f * t)));
            var driver = Shooter(Bullet(path, attached: true));
            driver.Place(1, new Vec2(50f, 50f), new Vec2(3f, 0f));

            StepToBullet(driver);
            for (var i = 1; i <= 5; ++i)
            {
                driver.Step();
                var bullet = Single(driver);
                var ship = driver.Battle.World.GetPosition(driver.Ship(1).Body);
                var t = i * Dt;
                var expected = new Vec2(1f + 2f * (float)Math.Cos(10f * t), 2f * (float)Math.Sin(10f * t));
                var offset = driver.Battle.World.Torus.Delta(ship, bullet.Position);
                Assert.AreEqual(expected.X, offset.X, Tolerance);
                Assert.AreEqual(expected.Y, offset.Y, Tolerance);
                Assert.Greater(bullet.LinearVelocity.Y, 10f);
            }
        }

        // A copy evaluates the same path from the owner's record, on time or late, with the same random values.
        [TestCase(0)]
        [TestCase(3)]
        public void ACopyFollowsTheOwnersPath(int delay)
        {
            var path = new TestPath((t, once, random) => Sample(x: once % 100 / 10f + 5f * t, y: random.NextFloat()));
            var link = new AuraTests.Link(Fixtures.CannonShip(Bullet(path), cooldown: 10f, energyCost: 0f));
            link.Owner.Control(1, systems: 1);

            var owner = new Dictionary<long, Vec2>();
            var copy = new Dictionary<long, Vec2>();
            for (var i = 0; i < 12; ++i)
            {
                link.Owner.Step();
                Record(link.Owner, owner);
                link.Capture();
                if (i >= delay) link.Deliver();
                link.Copy.Step();
                Record(link.Copy, copy);
            }

            Assert.Greater(copy.Count, 5);
            foreach (var pair in copy)
            {
                Assert.AreEqual(owner[pair.Key].X, pair.Value.X, Tolerance, $"tick {pair.Key}");
                Assert.AreEqual(owner[pair.Key].Y, pair.Value.Y, Tolerance, $"tick {pair.Key}");
            }
        }

        [Test]
        public void AParametricBulletHasNoOtherController()
        {
            var path = new TestPath(t => Sample());
            Assert.Throws<ArgumentException>(() => new BulletDefinition(0.25f, 10f, 10f, 1f, homing: true, path: path));
            Assert.Throws<ArgumentException>(() => new BulletDefinition(0.25f, 10f, 10f, 1f, rocket: true, path: path));
            Assert.Throws<ArgumentException>(() => new BulletDefinition(0.25f, 10f, 10f, 1f, lifetime: 1f, aura: true, path: path));
            Assert.Throws<ArgumentException>(() => new BulletDefinition(0.25f, 0f, 0f, 1f, lifetime: 1f, beamLength: 1f));
            Assert.IsTrue(Bullet(path).IsParametric);
            Assert.IsFalse(Bullet(path).InheritsParentVelocity);
        }

        private static readonly ShipDefinition Target = Fixtures.ShipWith(shield: new ResourceDefinition(0f));

        private static BulletDefinition Bullet(IParametricPath path, float speed = 0f, float push = 0f, float recoil = 0f,
            float parentVelocityEffect = 1f, BulletImpact impact = BulletImpact.FirstTarget, float beamLength = 0f,
            bool attached = false) =>
            new BulletDefinition(0.25f, speed, 0f, 10f, parentVelocityEffect: parentVelocityEffect, recoil: recoil,
                push: push, impact: impact, lifetime: 1f, beamLength: beamLength, attachedToParent: attached, path: path);

        private static ParametricSample Sample(float x = 0f, float y = 0f, float angle = 0f, float size = 1f,
            float length = 0f) => new ParametricSample(new Vec2(x, y), angle, size, length);

        // One shot at tick 2; slot 101 far away unless the test places it.
        private static Driver Shooter(BulletDefinition bullet, ShipDefinition enemy = null)
        {
            var driver = CannonTests.Duel(Fixtures.CannonShip(bullet, cooldown: 10f, energyCost: 0f), enemy);
            driver.Control(1, systems: 1);
            return driver;
        }

        private static BulletState StepToBullet(Driver driver)
        {
            driver.StepUntil(FirstShot);
            driver.Step();
            return Single(driver);
        }

        private static BulletState Single(Driver driver) => driver.Battle.Snapshot.Bullets.ToArray().Single();

        private static float Radius(Driver driver)
        {
            var bullets = driver.Battle.Bullets;
            for (var i = 0; i < bullets.Capacity; ++i)
                if (bullets.IsAlive(i) && !bullets[i].IsBeam) return driver.Battle.World.GetBulletRadius(bullets[i].Body);
            throw new InvalidOperationException("No bullet.");
        }

        private static float RayLength(Driver driver, in BulletState bullet) =>
            driver.Battle.World.Torus.Delta(bullet.Position, bullet.BeamEndPoint).Length;

        // The offsets from the muzzle over 6 ticks of a shot whose X is its RANDOM_ONCE seed and Y a RANDOM draw.
        private static List<Vec2> Track(ulong matchSeed)
        {
            var path = new TestPath((t, once, random) => Sample(x: once % 1000 / 100f, y: random.NextFloat()));
            var driver = CannonTests.Duel(Fixtures.CannonShip(Bullet(path), cooldown: 10f, energyCost: 0f), matchSeed: matchSeed);
            driver.Control(1, systems: 1);
            var offsets = new List<Vec2>();
            driver.StepUntil(FirstShot);
            for (var i = 0; i < 6; ++i)
            {
                driver.Step();
                offsets.Add(Single(driver).Position - new Vec2(51f, 50f));
            }
            return offsets;
        }

        private static void Record(Driver driver, Dictionary<long, Vec2> positions)
        {
            var bullets = driver.Battle.Snapshot.Bullets.ToArray();
            if (bullets.Length == 1) positions[driver.Battle.Snapshot.Tick] = bullets[0].Position;
        }

        private sealed class TestPath : IParametricPath
        {
            private readonly Func<float, uint, RandomState, ParametricSample> _evaluate;

            public TestPath(Func<float, ParametricSample> evaluate) : this((t, once, random) => evaluate(t)) { }
            public TestPath(Func<float, uint, RandomState, ParametricSample> evaluate) => _evaluate = evaluate;

            public readonly List<float> Times = new List<float>();

            public ParametricSample Evaluate(float t, uint onceSeed, RandomState random, bool withLength)
            {
                Times.Add(t);
                return _evaluate(t, onceSeed, random);
            }
        }
    }
}
