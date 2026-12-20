using System.Collections.Generic;
using System.Linq;
using CombatSimulation.Physics;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // Triggers of continuous beams (legacy beams are bullets): every condition runs. A Created child starts at the
    // muzzle (legacy RayCastCollider has not set the ray length yet); the others start at the ray's end.
    public class BeamTriggerTests
    {
        private const float Tolerance = 1e-3f;

        // Speed 10, range 2: 11 ticks.
        private static readonly BulletDefinition Child = new BulletDefinition(0.1f, 10f, 2f, 1f);
        private static readonly BulletDefinition Other = new BulletDefinition(0.1f, 10f, 2f, 2f);
        private static readonly BulletDefinition Third = new BulletDefinition(0.1f, 10f, 2f, 3f);

        // Weapon cooldown 0.2 s (10 ticks), activation cost 2, 25 energy per second, range 30, 50 damage per second.
        private static BeamDefinition Beam(bool detonateWhenDestroyed, params BulletTriggerDefinition[] triggers) =>
            new BeamDefinition(0, 0.2f, 2f, 25f, 30f, 50f, triggers: triggers, detonateWhenDestroyed: detonateWhenDestroyed);

        // The shooter at (50, 50) with its muzzle at (51, 50); the target 10 units ahead.
        private static Driver Duel(BeamDefinition beam)
        {
            var shooter = Fixtures.ShipWith(energy: new ResourceDefinition(1000f),
                barrels: new[] { new BarrelDefinition(new Vec2(1f, 0f), 0f) }, devices: new[] { beam });
            var driver = CannonTests.Duel(shooter, Fixtures.ShipWith(shield: new ResourceDefinition(0f)));
            driver.Place(101, new Vec2(60f, 50f), Vec2.Zero);
            driver.Control(1, systems: 1);
            return driver;
        }

        private static List<BattleEvent> ChildrenOf(IEnumerable<BattleEvent> events, EntityId parent) =>
            CannonTests.BulletSpawns(events).Where(e => e.ParentId == parent).ToList();

        private static BulletState State(Driver driver, EntityId id) =>
            driver.Battle.Snapshot.Bullets.ToArray().Single(b => b.Id == id);

        private static BulletEntity Ray(Driver driver) => driver.Battle.Bullets[Enumerable
            .Range(0, driver.Battle.Bullets.Capacity)
            .Single(i => driver.Battle.Bullets.IsAlive(i) && driver.Battle.Bullets[i].IsBeam)];

        [Test]
        public void ABeamRunsCreatedCooldownAndExpiredTriggers()
        {
            var beam = Beam(true,
                BulletTriggerDefinition.Spawn(BulletTriggerConditions.Created, Child),
                BulletTriggerDefinition.Spawn(BulletTriggerConditions.Cooldown, Other, cooldown: 0.1f),
                BulletTriggerDefinition.Spawn(BulletTriggerConditions.Expired, Third));
            var driver = Duel(beam);

            var events = new List<BattleEvent>();
            BattleEvent parent = default;
            var rayEnds = new Dictionary<long, Vec2>();
            for (var i = 0; i < 12; ++i)
            {
                var step = driver.StepCollecting();
                events.AddRange(step);
                if (parent.EntityId.IsNull)
                {
                    var spawn = CannonTests.BulletSpawns(step).SingleOrDefault(e => e.IsBeam);
                    if (spawn.EntityId.IsNull) continue;
                    parent = spawn;
                    // A Created child starts at the muzzle along the barrel, and moves in the spawn tick.
                    var created = State(driver, ChildrenOf(step, parent.EntityId).Single(e => e.BulletDefinition == Child).EntityId);
                    Assert.AreEqual(51.2f, created.Position.X, Tolerance);
                    Assert.AreEqual(50f, created.Position.Y, Tolerance);
                }
                rayEnds[driver.Tick] = Ray(driver).BeamEndPoint;
                foreach (var child in ChildrenOf(step, parent.EntityId).Where(e => e.BulletDefinition == Other))
                {
                    // A stage 12 child starts at the ray's end, on the target, and moves from the next tick.
                    var state = State(driver, child.EntityId);
                    Assert.AreEqual(rayEnds[driver.Tick].X, state.Position.X, Tolerance);
                    Assert.AreEqual(50f, state.Position.Y, Tolerance);
                    Assert.Greater(state.Position.X, 55f);
                }
            }

            var cooldown = ChildrenOf(events, parent.EntityId).Where(e => e.BulletDefinition == Other).Select(e => e.Tick);
            CollectionAssert.AreEqual(new[] { parent.Tick, parent.Tick + 5, parent.Tick + 10 }, cooldown.ToArray());

            // The release stops the beam: it counts as expired.
            driver.Control(1, systems: 0);
            var release = driver.StepCollecting(2);
            var removal = CannonTests.BulletRemovals(release).Single(e => e.EntityId == parent.EntityId);
            Assert.AreEqual(RemovalReason.Disposal, removal.RemovalReason);
            Assert.AreEqual(BulletTriggerConditions.Expired | BulletTriggerConditions.Destroyed, removal.RemovalConditions);
            var expired = ChildrenOf(release, parent.EntityId).Single(e => e.BulletDefinition == Third);
            Assert.AreEqual(removal.Tick, expired.Tick);
            Assert.Less(expired.Sequence, removal.Sequence);
        }

        // Legacy DetonateAction on Hit destroys the beam. ContinuousCannon resets its timer only on a release, so a held
        // key fires a new beam when the barrel is ready (3 ticks), before the weapon cooldown (10 ticks).
        [TestCase(true)]
        [TestCase(false)]
        public void ADetonateTriggerOnHitStopsTheBeamAndTheHeldKeyFiresAgain(bool detonateWhenDestroyed)
        {
            var beam = Beam(detonateWhenDestroyed,
                BulletTriggerDefinition.Detonate(BulletTriggerConditions.Hit),
                BulletTriggerDefinition.Spawn(BulletTriggerConditions.Destroyed, Child),
                BulletTriggerDefinition.Spawn(BulletTriggerConditions.Detonated, Other));
            var driver = Duel(beam);

            var events = driver.StepCollecting(10); // ticks 2-10
            var beams = CannonTests.BulletSpawns(events).Where(e => e.IsBeam).ToList();
            var first = beams[0].Tick;
            CollectionAssert.AreEqual(new[] { first, first + 3, first + 6 }, beams.Select(e => e.Tick).ToArray());

            var removal = CannonTests.BulletRemovals(events).Single(e => e.EntityId == beams[0].EntityId);
            Assert.AreEqual(RemovalReason.Death, removal.RemovalReason);
            Assert.AreEqual(first, removal.Tick);
            var expected = detonateWhenDestroyed
                ? BulletTriggerConditions.Destroyed | BulletTriggerConditions.Detonated
                : BulletTriggerConditions.Destroyed;
            Assert.AreEqual(expected, removal.RemovalConditions);
            var children = ChildrenOf(events, beams[0].EntityId).Select(e => e.BulletDefinition).ToArray();
            CollectionAssert.AreEqual(detonateWhenDestroyed ? new[] { Child, Other } : new[] { Child }, children);
        }

        // A beam's field sits at its ray end, so it pulls the target the ray touches toward the shooter.
        [Test]
        public void ABeamsFieldPullsAtTheRayEnd()
        {
            float TargetVelocity(params BulletTriggerDefinition[] triggers)
            {
                var driver = Duel(Beam(true, triggers));
                driver.StepCollecting(6);
                Assert.Greater(Ray(driver).BeamEndPoint.X, 55f);
                return driver.Battle.World.GetLinearVelocity(driver.Ship(101).Body).X;
            }

            var field = TargetVelocity(BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 20f, 100f));
            Assert.Less(field, TargetVelocity() - 0.1f);
        }

        [Test]
        public void AChargedBeamsChildrenTakeItsCharge()
        {
            var beam = BeamDefinition.Charged(0, 1f, 10f, 30f, 50f, 0.5f,
                triggers: new[] { BulletTriggerDefinition.Spawn(BulletTriggerConditions.Expired, Child) });
            var charged = beam.WithCharge(0.5f);
            Assert.AreEqual(1, charged.Triggers.Count);
            Assert.AreEqual(0.5f, charged.Triggers[0].Bullet.Charge);
            Assert.AreSame(Child, charged.Triggers[0].Bullet.Uncharged);
            Assert.AreSame(beam, beam.WithCharge(1f));
        }
    }
}
