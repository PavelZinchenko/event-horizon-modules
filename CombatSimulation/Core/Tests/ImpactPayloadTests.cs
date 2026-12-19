using System.Collections.Generic;
using System.Linq;
using CombatSimulation.Physics;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // Effect combinations of one payload (ImpactPayload, ImpactApplier): entry order, repeated entries, and push,
    // falloff and the ramp on every delivery. The shooter stands at (50, 50); its muzzle, every bullet and the beam
    // origin are at (51, 50).
    public class ImpactPayloadTests
    {
        private const float Tolerance = 1e-3f;
        private const float Tick = Battle.TickDuration;

        private static readonly Vec2 Shooter = new Vec2(50f, 50f);

        private static ImpactPayload Payload(params ImpactEntry[] entries) => new ImpactPayload(entries);

        // A still area of radius 5 and scale 10 that hits each target once (0.3 s).
        private static BulletDefinition Area(ImpactPayload payload) =>
            new BulletDefinition(5f, 0f, 0f, 0f, impact: BulletImpact.AllTargets, lifetime: 0.3f, scale: 10f,
                payload: payload);

        // A still cloud of radius 5 and scale 10 over time (0.2 s: 11 ticks).
        private static BulletDefinition Cloud(ImpactPayload payload) =>
            new BulletDefinition(5f, 0f, 0f, 0f, impact: BulletImpact.OverTime, lifetime: 0.2f, scale: 10f,
                payload: payload);

        // No shield, no resistances; mass 4, so sqrt(mass) is 2.
        private static ShipDefinition Target() =>
            Fixtures.ShipWith(mass: 4f, armor: 200f, shield: new ResourceDefinition(0f));

        private static Driver Fire(BulletDefinition bullet, Vec2 target, Vec2 velocity = default)
        {
            var driver = CannonTests.Duel(Fixtures.CannonShip(bullet, cooldown: 10f, energyCost: 0f), Target());
            driver.Place(101, target, velocity);
            driver.Control(1, systems: 1);
            return driver;
        }

        private static NetPair FireRemote(BulletDefinition bullet, Vec2 target)
        {
            var p = new NetPair(Fixtures.CannonShip(bullet, cooldown: 10f, energyCost: 0f), Target());
            foreach (var driver in new[] { p.A, p.B })
            {
                driver.Place(1, Shooter, Vec2.Zero);
                driver.Place(101, target, Vec2.Zero);
            }
            p.B.Control(1, systems: 1);
            return p;
        }

        private static Vec2 Velocity(Driver driver) => driver.Battle.World.GetLinearVelocity(driver.Ship(101).Body);
        private static float Spin(Driver driver) => driver.Battle.World.GetAngularVelocity(driver.Ship(101).Body);

        // Legacy runs the actions in order: a roll of 90 degrees/s, then a slow-down to half, leaves half the roll; the
        // other order leaves all of it.
        [TestCase(true, 0.25f)]
        [TestCase(false, 0.5f)]
        public void RollAndSlowDownActInPayloadOrder(bool rollFirst, float turns)
        {
            var roll = new ImpactEntry(ImpactKind.Roll, 1f);
            var slowDown = new ImpactEntry(ImpactKind.SlowDown, 1f);
            var driver = Fire(Area(rollFirst ? Payload(roll, slowDown) : Payload(slowDown, roll)), new Vec2(54f, 50f));
            // Read the spin in the tick of the hit: the engine turns the ship back to its course afterwards.
            for (var i = 0; i < 10 && !driver.StepCollecting().Any(e => e.Kind == BattleEventKind.Hit); ++i) { }
            Assert.AreEqual(turns * (float)System.Math.PI, Spin(driver), Tolerance);
        }

        // Two slow-downs to half leave a quarter: they multiply, they do not add.
        [Test]
        public void SlowDownsMultiply()
        {
            var slowDown = new ImpactEntry(ImpactKind.SlowDown, 1f);
            var driver = Fire(Area(Payload(slowDown, slowDown)), new Vec2(54f, 50f), new Vec2(0f, 4f));
            driver.Step(10);
            Assert.AreEqual(1f, Velocity(driver).Y, Tolerance);
        }

        // Legacy RadialPushAction over time pulls by power x the tick: 8 per second on mass 4 is 0.04 u/s per tick.
        [Test]
        public void APullOverTimePullsEveryTick()
        {
            var cloud = Cloud(Payload(new ImpactEntry(ImpactKind.RadialPush, -8f)));
            var driver = Fire(cloud, new Vec2(54f, 50f));
            driver.Step(30);
            Assert.AreEqual(-0.04f * cloud.LifetimeTicks, Velocity(driver).X, Tolerance);
        }

        // Falloff over time: 10 per second x 0.6 at distance 4 (legacy GetFalloff: (5 + 2 - 4) / 5).
        [Test]
        public void FalloffOverTimeScalesEachTick()
        {
            var cloud = Cloud(Payload(ImpactEntry.Damage(0, 10f, true)));
            var driver = Fire(cloud, new Vec2(55f, 50f));
            driver.Step(30);
            Assert.AreEqual(200f - 10f * 0.6f * Tick * cloud.LifetimeTicks, driver.Ship(101).Armor.Value, Tolerance);
        }

        // One damage type twice over time, with and without falloff: two rates.
        [Test]
        public void ADamageTypeCanRepeatOverTime()
        {
            var cloud = Cloud(Payload(ImpactEntry.Damage(0, 10f), ImpactEntry.Damage(0, 10f, true)));
            var driver = Fire(cloud, new Vec2(55f, 50f));
            driver.Step(30);
            Assert.AreEqual(200f - 10f * 1.6f * Tick * cloud.LifetimeTicks, driver.Ship(101).Armor.Value, Tolerance);
        }

        // Legacy ProgressiveDamageAction on a bullet: the ramp grows from the second contact tick.
        [Test]
        public void ABulletOverTimeRampsItsDamage()
        {
            var cloud = Cloud(Payload(ImpactEntry.Damage(0, 10f),
                new ImpactEntry(ImpactKind.ProgressiveDamage, 50f, 0, 1f)));
            var driver = Fire(cloud, new Vec2(54f, 50f));
            driver.Step(30);
            var ticks = cloud.LifetimeTicks;
            var expected = 10f * Tick * ticks + (float)ImpactPayload.RampDamage(50f, 1f, 0, ticks);
            Assert.AreEqual(200f - expected, driver.Ship(101).Armor.Value, Tolerance);
        }

        // The target owner pulls its ship from its copy of the cloud, one tick of the interval at a time.
        [Test]
        public void ARemoteTargetOwnerPullsFromItsCopy()
        {
            var cloud = Cloud(Payload(ImpactEntry.Damage(0, 10f), new ImpactEntry(ImpactKind.RadialPush, -8f)));
            var p = FireRemote(cloud, new Vec2(54f, 50f));
            p.HoldHitsFromB = true;
            p.Step(2);
            var pull = p.HeldHits.Single(h => h.Effect == HitEffect.RadialPush);
            Assert.AreEqual(-8f, pull.Amount);
            Assert.AreEqual(HitImpactKind.DamageOverTime, pull.ImpactKind);
            Assert.AreEqual(1, pull.Entry);
            Assert.IsFalse(pull.HasPush, "The interval carries a rate, not an impulse.");

            p.ReleaseHits();
            p.HoldHitsFromB = false;
            p.Step(30);
            Assert.AreEqual(-0.04f * cloud.LifetimeTicks, Velocity(p.A).X, 0.05f);
            Assert.AreEqual(200f - 10f * Tick * cloud.LifetimeTicks, p.A.Ship(101).Armor.Value, Tolerance);
        }

        // A damage interval with falloff: the target owner scales each tick by the falloff of its copy.
        [Test]
        public void ARemoteTargetOwnerScalesFalloffFromItsCopy()
        {
            var cloud = Cloud(Payload(ImpactEntry.Damage(0, 10f, true)));
            var p = FireRemote(cloud, new Vec2(55f, 50f));
            p.Step(30);
            Assert.AreEqual(200f - 10f * 0.6f * Tick * cloud.LifetimeTicks, p.A.Ship(101).Armor.Value, 0.15f);
        }

        // Two slow-downs over time are two intervals: the entry keeps them apart.
        [Test]
        public void TwoSlowDownsOverTimeAreTwoIntervals()
        {
            var slowDown = new ImpactEntry(ImpactKind.SlowDown, 1f);
            var p = FireRemote(Cloud(Payload(ImpactEntry.Damage(0, 10f), slowDown, slowDown)), new Vec2(54f, 50f));
            p.HoldHitsFromB = true;
            p.Step(30);
            var starts = p.HeldHits.Where(h => h.Effect == HitEffect.SlowDown && h.ContactState == HitContactState.Start)
                .ToList();
            CollectionAssert.AreEquivalent(new byte[] { 1, 2 }, starts.Select(h => h.Entry));
            Assert.AreEqual(2, p.HeldHits.Count(h => h.Effect == HitEffect.SlowDown && h.ContactState == HitContactState.End));
        }

        // A beam with PullToCenter (TractorBeam): legacy pulls toward the beam origin; its own velocity is zero, so a
        // Push entry pushes nothing.
        [Test]
        public void ABeamPullsTowardItsOrigin()
        {
            var tractor = new BeamDefinition(0, 0.1f, 0f, 0f, 20f, 0f,
                payload: Payload(new ImpactEntry(ImpactKind.RadialPush, -8f), new ImpactEntry(ImpactKind.Push, 100f)));
            var driver = CannonTests.Duel(BeamShip(tractor), Target());
            driver.Place(101, new Vec2(56f, 50f), Vec2.Zero);
            driver.Control(1, systems: 1);
            var hits = 0;
            for (var i = 0; i < 20; ++i)
                hits += driver.StepCollecting().Count(e => e.Kind == BattleEventKind.Hit);
            Assert.Greater(hits, 0);
            Assert.AreEqual(-0.04f * hits, Velocity(driver).X, Tolerance);
            Assert.AreEqual(0f, Velocity(driver).Y, Tolerance);
        }

        // A beam with two damage types deals both per second.
        [Test]
        public void ABeamDealsEachDamageEntry()
        {
            var beam = new BeamDefinition(0, 0.1f, 0f, 0f, 20f, 0f,
                payload: Payload(ImpactEntry.Damage(0, 50f), ImpactEntry.Damage(1, 25f)));
            var driver = CannonTests.Duel(BeamShip(beam), Target());
            driver.Place(101, new Vec2(56f, 50f), Vec2.Zero);
            driver.Control(1, systems: 1);
            var hits = 0;
            for (var i = 0; i < 20; ++i)
                hits += driver.StepCollecting().Count(e => e.Kind == BattleEventKind.Hit);
            Assert.Greater(hits, 0);
            Assert.AreEqual(200f - 75f * Tick * hits, driver.Ship(101).Armor.Value, Tolerance);
        }

        // A beam's falloff is around its origin, with the beam's scale (legacy Body.WorldScale).
        [Test]
        public void ABeamFallsOffAroundItsOrigin()
        {
            var beam = new BeamDefinition(0, 0.1f, 0f, 0f, 20f, 0f, scale: 10f,
                payload: Payload(ImpactEntry.Damage(0, 50f, true)));
            Assert.AreEqual(0.6f, beam.Falloff(4f, 2f), Tolerance);
            Assert.AreEqual(1f, new BeamDefinition(0, 0.1f, 0f, 0f, 20f, 50f).Falloff(4f, 2f), "No scale, no falloff.");

            var driver = CannonTests.Duel(BeamShip(beam), Target());
            driver.Place(101, new Vec2(55f, 50f), Vec2.Zero);
            driver.Control(1, systems: 1);
            var hits = 0;
            for (var i = 0; i < 20; ++i)
                hits += driver.StepCollecting().Count(e => e.Kind == BattleEventKind.Hit);
            Assert.Greater(hits, 0);
            Assert.AreEqual(200f - 50f * 0.6f * Tick * hits, driver.Ship(101).Armor.Value, Tolerance);
        }

        // The mapper keeps database order; a payload names its first damage type for the candidates.
        [Test]
        public void ThePrimaryDamageTypeIsTheFirstDamageEntry()
        {
            var payload = Payload(new ImpactEntry(ImpactKind.SlowDown, 1f), new ImpactEntry(ImpactKind.Repair, 1f, 2, 1f),
                ImpactEntry.Damage(1, 5f));
            Assert.AreEqual(1, payload.PrimaryDamageType);
            Assert.AreEqual(2, Payload(new ImpactEntry(ImpactKind.Repair, 1f, 2, 1f)).PrimaryDamageType);
            Assert.Throws<System.ArgumentException>(() =>
                new BulletDefinition(1f, 1f, 1f, 5f, payload: Payload(ImpactEntry.Damage(0, 1f))),
                "A payload replaces the scalar effects.");
            Assert.Throws<System.ArgumentException>(() => Payload(new ImpactEntry(ImpactKind.SlowDown, 1f, falloff: true)));
            Assert.Throws<System.ArgumentOutOfRangeException>(() => Payload(new ImpactEntry(ImpactKind.SlowDown, -1f)));
            Assert.DoesNotThrow(() => Payload(new ImpactEntry(ImpactKind.Push, -1f)));
        }

        private static ShipDefinition BeamShip(BeamDefinition beam) =>
            Fixtures.ShipWith(energy: new ResourceDefinition(1000f),
                barrels: new[] { new BarrelDefinition(new Vec2(1f, 0f)) }, devices: new DeviceDefinition[] { beam });
    }
}
