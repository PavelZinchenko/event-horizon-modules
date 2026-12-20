using System;
using System.Collections.Generic;
using System.Linq;
using CombatSimulation.Modes;
using CombatSimulation.Physics;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // Black hole (docs/combat_simulator/core_weapons.md, "Black hole pull"): the pull field and the Devour
    // contact rules.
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

        private static Driver Duel(ShipDefinition enemy = null, Vec2? enemyAt = null, IReadOnlyList<AsteroidSetup> asteroids = null,
            ShipDefinition own = null)
        {
            var driver = new Driver(new BattleSetup(new BattleId(1), 7, new List<UnitSetup>
            {
                new UnitSetup(new UnitId(1), 0, own ?? Fixtures.Ship),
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

        // Field triggers (legacy GravityField on any condition): a Created field pulls as the definition's field.
        [Test]
        public void ACreatedFieldTriggerPullsAsTheDefinitionsField()
        {
            var driver = Duel(enemyAt: new Vec2(60f, 50f));
            AddBullet(driver, 20001, Center, 0, new BulletDefinition(2f, 0f, 0f, 0f, lifetime: 10f,
                impact: BulletImpact.AllTargets, triggers: new[]
                {
                    BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 30f, 60f),
                    BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 30f, 40f),
                }));
            Pull(driver);

            AreNear(new Vec2(-Change(10f), 0f), Velocity(driver, 101));
        }

        // A Cooldown field adds one field at stage 12 of the spawn tick, then one every period; each acts from the next
        // tick. Without a cooldown it adds one every tick.
        [TestCase(0.1f, 5, 0, 0)]
        [TestCase(0.1f, 6, 1, 0)]
        [TestCase(0.1f, 10, 1, 0)]
        [TestCase(0.1f, 11, 2, 0)]
        [TestCase(0f, 8, 3, 0)]
        [TestCase(0.1f, 11, 5, 3)]
        public void ACooldownFieldCountsItsRuns(float cooldown, long tick, int count, int hits)
        {
            var trigger = BulletTriggerDefinition.Field(BulletTriggerConditions.Cooldown | BulletTriggerConditions.Hit,
                30f, 1f, cooldown);
            var bullet = new BulletEntity { SpawnTick = 5, FieldHits = hits > 0 ? new[] { hits } : null };
            Assert.AreEqual(count, PullFields.Count(bullet, trigger, 0, tick));
        }

        // Each Hit run adds one field on the owner; the field does not stop the bullet.
        [Test]
        public void AHitFieldAddsAFieldPerHit()
        {
            var driver = Duel(enemyAt: new Vec2(53f, 50f));
            var hole = AddBullet(driver, 20001, Center, 0, new BulletDefinition(2f, 0f, 0f, 1f, lifetime: 10f,
                impact: BulletImpact.AllTargets, triggers: new[]
                {
                    BulletTriggerDefinition.Field(BulletTriggerConditions.Hit, 30f, 100f),
                }));
            Assert.AreEqual(0, PullFields.Count(Bullet(driver, hole), Bullet(driver, hole).Triggers[0], 0, driver.Tick));
            driver.Step();

            Assert.IsTrue(IsAlive(driver, hole));
            Assert.AreEqual(1, PullFields.Count(Bullet(driver, hole), Bullet(driver, hole).Triggers[0], 0, driver.Tick));
            var world = driver.Battle.World;
            world.SetLinearVelocity(driver.Ship(101).Body, Vec2.Zero);
            var distance = world.Torus.Delta(world.GetPosition(driver.Ship(101).Body), Center).Length;
            Pull(driver);
            Assert.AreEqual(-Change(distance), Velocity(driver, 101).X, Tolerance);
        }

        [Test]
        public void AFieldTriggerValidatesItsValues()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                BulletTriggerDefinition.Field(BulletTriggerConditions.Expired, 1f, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 0f, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 1f, float.NaN));
            var field = BulletTriggerDefinition.Field(BulletTriggerConditions.Created, 1f, 1f);
            Assert.IsTrue(field.IsField);
            Assert.IsFalse(field.IsDetonate);
            Assert.IsFalse(field.IsSpawn);
            var bullet = new BulletDefinition(1f, 0f, 0f, 0f, lifetime: 1f, triggers: new[] { field });
            Assert.IsTrue(bullet.HasPull);
            Assert.IsFalse(bullet.HasSpawnTriggers);
            Assert.AreSame(field, bullet.WithCharge(0.5f).Triggers[0]);
        }

        // The built-in black hole's contact (ammunition 146): Devour 50 and Teleport 100, once per new contact.
        private static BulletDefinition Devourer(float radius = 2f) => new BulletDefinition(radius, 0f, 0f, 50f,
            lifetime: 10f, impact: BulletImpact.AllTargets, effects: new ImpactEffects(teleport: 100f, devour: true));

        private static readonly EngineDefinition IdleEngine = new EngineDefinition(0f, 0f, 0f, 0f);

        private static ShipDefinition Hull(bool immune = false, IReadOnlyList<DeviceDefinition> devices = null,
            IReadOnlyList<BarrelDefinition> barrels = null, IReadOnlyList<SatelliteDefinition> satellites = null) =>
            new ShipDefinition(1f, 10f, IdleEngine, 1000f, new ResourceDefinition(0f), new ResourceDefinition(1000f),
                barrels: barrels, devices: devices, teleportImmune: immune, satellites: satellites);

        private static bool IsAlive(Driver driver, EntityId bullet) =>
            driver.Battle.Snapshot.Bullets.ToArray().Any(b => b.Id == bullet);

        private static BattleEvent ShipRemoval(IEnumerable<BattleEvent> events, EntityId ship) =>
            events.Single(e => e.Kind == BattleEventKind.Removal && !e.IsBullet && e.EntityId == ship);

        private static RemovalReason Removal(IEnumerable<BattleEvent> events, EntityId bullet) =>
            CannonTests.BulletRemovals(events).Single(e => e.EntityId == bullet).RemovalReason;

        [Test]
        public void ABeamCanDevour() => Assert.IsTrue(
            new BeamDefinition(0, 0f, 0f, 0f, 20f, 100f, effects: new ImpactEffects(devour: true)).Payload.Devour);

        // A ship takes the damage and the teleport; the black hole flies on.
        [Test]
        public void AShipTakesTheDamageAndTheTeleport()
        {
            var driver = Duel(Hull(), new Vec2(52f, 50f));
            var hole = AddBullet(driver, 20001, Center, 0, Devourer());
            driver.Step();

            Assert.AreEqual(950f, driver.Ship(101).Armor.Value, Tolerance);
            AreNear(driver.Battle.World.Torus.Wrap(new Vec2(152f, 50f)), driver.Battle.World.GetPosition(driver.Ship(101).Body));
            Assert.IsTrue(IsAlive(driver, hole));
        }

        // A ship that the hole's damage kills dies without death effects, here and in its roster record.
        [Test]
        public void AShipThatTheHoleKillsDiesSilently()
        {
            var driver = Duel(Hull(), new Vec2(52f, 50f));
            var id = driver.Ship(101).Id;
            AddBullet(driver, 20001, Center, 0, new BulletDefinition(2f, 0f, 0f, 5000f, lifetime: 10f,
                impact: BulletImpact.AllTargets, effects: new ImpactEffects(teleport: 100f, devour: true)));
            var events = driver.StepCollecting();

            Assert.AreEqual(UnitStatus.Destroyed, driver.Status(101));
            var removal = ShipRemoval(events, id);
            Assert.AreEqual(RemovalReason.Death, removal.RemovalReason);
            Assert.AreEqual(DeathEffect.None, removal.DeathEffect);
        }

        // A ship that survives the hole and dies of other damage in a later tick keeps its death effects.
        [Test]
        public void ALaterDeathKeepsItsEffects()
        {
            var driver = Duel(Hull(), new Vec2(52f, 50f));
            var id = driver.Ship(101).Id;
            AddBullet(driver, 20001, Center, 0, Devourer());
            driver.Step();
            Assert.AreEqual(UnitStatus.Active, driver.Status(101));

            var landing = driver.Battle.World.GetPosition(driver.Ship(101).Body);
            AddBullet(driver, 20002, landing, 0, new BulletDefinition(0.5f, 0f, 0f, 5000f, lifetime: 10f));
            var events = driver.StepCollecting();

            Assert.AreEqual(UnitStatus.Destroyed, driver.Status(101));
            Assert.AreEqual(DeathEffect.Normal, ShipRemoval(events, id).DeathEffect);
        }

        // A starbase or Special ship takes the damage, does not move, and the black hole collapses (dies).
        [Test]
        public void AStarbaseTakesTheDamageAndTheHoleCollapses()
        {
            var driver = Duel(Hull(immune: true), new Vec2(52f, 50f));
            var hole = AddBullet(driver, 20001, Center, 0, Devourer());
            var events = driver.StepCollecting();

            Assert.AreEqual(950f, driver.Ship(101).Armor.Value, Tolerance);
            AreNear(new Vec2(52f, 50f), driver.Battle.World.GetPosition(driver.Ship(101).Body));
            Assert.AreEqual(RemovalReason.Death, Removal(events, hole));
        }

        [Test]
        public void AnAsteroidDiesAndTheHoleFliesOn()
        {
            var driver = Duel(asteroids: new[] { new AsteroidSetup(new Vec2(50f, 30f), Vec2.Zero, 4f, 80f, 1600f, 1f) });
            var world = driver.Battle.World;
            world.SetPose(driver.Battle.Asteroids.Items[0].Body, new Vec2(50f, 30f), 0f);
            world.SetLinearVelocity(driver.Battle.Asteroids.Items[0].Body, Vec2.Zero);
            var hole = AddBullet(driver, 20001, new Vec2(50f, 30f), 0, Devourer());
            var events = driver.StepCollecting();

            Assert.IsNull(driver.Battle.Asteroids.Items[0]);
            Assert.IsTrue(IsAlive(driver, hole));
            var removal = events.Single(e => e.Kind == BattleEventKind.AsteroidRemoval);
            Assert.AreEqual(RemovalReason.Death, removal.RemovalReason);
            Assert.AreEqual(DeathEffect.None, removal.DeathEffect);
        }

        [Test]
        public void ADroneDiesAndTheHoleFliesOn()
        {
            var driver = DroneBayTests.Start();
            var drone = DroneBayTests.Launch(driver);
            DroneBayTests.Place(driver, drone, new Vec2(80f, 80f));
            var id = drone.Id;
            var hole = AddBullet(driver, 20001, new Vec2(80f, 80f), 1, Devourer());
            var events = driver.StepCollecting();

            Assert.IsNull(driver.Battle.FindShip(id));
            Assert.IsTrue(IsAlive(driver, hole));
            Assert.AreEqual(DeathEffect.None, ShipRemoval(events, id).DeathEffect);
        }

        [Test]
        public void ADecoyDies()
        {
            var driver = Duel(own: Hull(devices: new[] { new DecoyDefinition(10f, 20f, 1, 4f, 15f, 1000f) }));
            driver.Place(1, Center, Vec2.Zero);
            driver.Control(1, systems: 1);
            driver.Control(1, systems: 0, tick: driver.Tick + 1);
            driver.Step();
            var decoy = Enumerable.Range(0, driver.Battle.ShipEntryCount).Select(driver.Battle.GetShipEntry)
                .Single(s => s != null && s.IsDecoy);
            driver.Battle.World.SetPose(decoy.Body, new Vec2(80f, 80f), 0f);
            var id = decoy.Id;
            AddBullet(driver, 20001, new Vec2(80f, 80f), 1, Devourer());
            var events = driver.StepCollecting();

            Assert.IsNull(driver.Battle.FindShip(id));
            Assert.AreEqual(DeathEffect.None, ShipRemoval(events, id).DeathEffect);
        }

        // A part of a ship takes the damage only.
        [Test]
        public void ARepairBotTakesTheDamageOnly()
        {
            var driver = Duel(own: Hull(devices: new[] { new RepairBotDefinition(2f, 1f, 15f, 0.5f, 1.5f, 1000f, 10f) }));
            driver.Place(1, Center, Vec2.Zero);
            driver.Control(1, systems: 1);
            driver.Step();
            var bot = driver.Battle.RepairBots.Items.Single(b => b != null);
            driver.Battle.World.SetPose(bot.Body, new Vec2(80f, 80f), 0f);
            AddBullet(driver, 20001, new Vec2(80f, 80f), 1, Devourer(0.5f));
            driver.Step();

            Assert.AreSame(bot, driver.Battle.RepairBots.Items.Single(b => b != null));
            Assert.AreEqual(950f, bot.HitPoints, Tolerance);
        }

        [Test]
        public void ADestructibleSatelliteTakesTheDamageOnly()
        {
            var satellite = new SatelliteDefinition(new Vec2(-1f, 2.2f), 0f, 0.4f, shapes: new[] { HullShape.Circle(Vec2.Zero, 0.5f) },
                hitPoints: 1000f, respawnTime: 2f);
            var driver = Duel(own: Hull(barrels: new[] { new BarrelDefinition(new Vec2(0.4f, 0f), satellite: 0) },
                devices: new[] { new CannonDefinition(0, 0.1f, 0f, 0f, new BulletDefinition(0.1f, 20f, 50f, 1f)) },
                satellites: new[] { satellite }));
            driver.Place(1, Center, Vec2.Zero);
            driver.Step(100);
            var entity = driver.Ship(1).GetSatellite(0);
            Assert.IsFalse(entity.Destroyed);
            AddBullet(driver, 20001, driver.Battle.World.GetPosition(entity.Body), 1, Devourer(0.3f));
            driver.Step();

            Assert.IsFalse(entity.Destroyed);
            Assert.AreEqual(950f, entity.HitPoints, Tolerance);
        }

        // A missile dies whatever its hit points; the black hole flies on.
        [Test]
        public void AMissileDiesAndTheHoleFliesOn()
        {
            var driver = Duel();
            var missile = AddBullet(driver, 20002, Center, 1, new BulletDefinition(0.2f, 15f, 30f, 8f, hitPoints: 1000f));
            var hole = AddBullet(driver, 20001, Center, 0, Devourer());
            var events = driver.StepCollecting();

            Assert.AreEqual(RemovalReason.Death, Removal(events, missile));
            Assert.IsTrue(IsAlive(driver, hole));
        }

        // A segment takes the damage only, the teleport destroys none, and nothing tears off. Fixed segments 1 and 2
        // pass the damage the tail cannot take to the ship (legacy FixedWormSegment.Affect).
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(4)]
        public void ASegmentTakesTheDamageOnly(int number)
        {
            var driver = Worm(number, out var segment);
            Assert.IsNotNull(driver.Battle.FindSegment(segment));
            Assert.AreEqual(0, driver.Battle.Snapshot.Segments.ToArray().Count(s => s.Detached));
            AreNear(new Vec2(80f, 50f), driver.Battle.World.GetPosition(driver.Ship(101).Body));
        }

        // A worm with a grown tail; a small black hole on the given segment for one step.
        private static Driver Worm(int number, out EntityId segment)
        {
            var worm = Hull(devices: new DeviceDefinition[] { new WormTailDefinition(0.3f, 10, 5f, 0.45f, 0.35f, 0.4419455f) });
            var driver = Duel(worm, new Vec2(80f, 50f));
            driver.Battle.World.TeleportGroup(driver.Ship(101).Body, new Vec2(80f, 50f), 0f);
            driver.Step(30);
            var target = driver.Battle.Snapshot.Segments.ToArray().Select(s => driver.Battle.FindSegment(s.Id))
                .Single(s => s.Number == number);
            segment = target.Id;
            AddBullet(driver, 20001, driver.Battle.World.GetPosition(target.Body), 0, Devourer(0.05f));
            driver.Step();
            return driver;
        }

        // A shield contact takes the damage, and the ship teleports as through its hull.
        [Test]
        public void AShieldTakesTheDamageAndTheShipTeleports()
        {
            var shielded = Fixtures.ShipWith(armor: 100f, shield: new ResourceDefinition(0f), energy: new ResourceDefinition(100f),
                devices: new[] { ShieldDefinition.EnergyShield(5f, 1f, 1f, 1.5f) });
            var driver = Duel(shielded);
            driver.Control(101, systems: 1);
            driver.Step();
            driver.Place(101, new Vec2(52f, 50f), Vec2.Zero);
            AddBullet(driver, 20001, Center, 0, Devourer());
            driver.Step();

            Assert.AreEqual(100f, driver.Ship(101).Armor.Value, Tolerance);
            Assert.Less(driver.Ship(101).Energy.Value, 95f);
            AreNear(driver.Battle.World.Torus.Wrap(new Vec2(152f, 50f)), driver.Battle.World.GetPosition(driver.Ship(101).Body));
        }

        // A remote drone: the black hole's owner sends a Devour record; the drone's owner kills it when it arrives.
        [Test]
        public void ARemoteDroneDiesByItsOwnersRecord()
        {
            var pair = new NetPair(Fixtures.Ship, DroneBayTests.Carrier());
            pair.A.Control(101, systems: 1);
            pair.Step(25);
            var id = pair.A.Battle.Snapshot.Ships.ToArray().Single(s => s.IsDrone).Id;
            foreach (var driver in new[] { pair.A, pair.B })
                DroneBayTests.Place(driver, driver.Battle.FindShip(id), new Vec2(80f, 100f));
            AddBullet(pair.B, 20001, new Vec2(80f, 100f), 0, Devourer(), owner: NetPair.OwnerB);
            pair.HoldHitsFromB = true;
            pair.Step();

            var record = pair.HeldHits.Single(h => h.TargetId == id);
            Assert.AreEqual(HitEffect.Devour, record.Effect);
            Assert.IsFalse(record.TargetIsBullet);
            Assert.IsNotNull(pair.A.Battle.FindShip(id));
            pair.ReleaseHits();
            pair.HoldHitsFromB = false;
            var events = new List<BattleEvent>();
            for (var i = 0; i < 2; ++i)
            {
                pair.Step();
                foreach (var item in pair.A.Battle.Snapshot.Events) events.Add(item);
            }
            Assert.IsNull(pair.A.Battle.FindShip(id));
            Assert.IsNull(pair.B.Battle.FindShip(id));
            Assert.AreEqual(DeathEffect.None, ShipRemoval(events, id).DeathEffect);
        }

        // A remote decoy follows the contact rule: the black hole's owner sends the contact; the decoy's owner kills it.
        [Test]
        public void ARemoteDecoyDiesByTheContactRecord()
        {
            var pair = new NetPair(Fixtures.Ship, Hull(devices: new[] { new DecoyDefinition(10f, 20f, 1, 4f, 15f, 1000f) }));
            pair.A.Control(101, systems: 1);
            pair.A.Control(101, systems: 0, tick: pair.A.Tick + 1);
            pair.Step(3);
            var id = pair.A.Battle.Snapshot.Ships.ToArray().Single(s => s.IsDecoy).Id;
            foreach (var driver in new[] { pair.A, pair.B })
                driver.Battle.World.SetPose(driver.Battle.FindShip(id).Body, new Vec2(80f, 100f), 0f);
            AddBullet(pair.B, 20001, new Vec2(80f, 100f), 0, Devourer(), owner: NetPair.OwnerB);
            pair.HoldHitsFromB = true;
            pair.Step();

            var record = pair.HeldHits.Single(h => h.TargetId == id);
            Assert.AreEqual(HitEffect.Devour, record.Effect);
            Assert.IsTrue(record.TargetIsBullet);
            pair.ReleaseHits();
            pair.HoldHitsFromB = false;
            pair.Step(2);
            Assert.IsNull(pair.A.Battle.FindShip(id));
            Assert.IsNull(pair.B.Battle.FindShip(id));
        }

        // Submit refuses a Devour record on a bullet, and on a ship that is not a drone.
        [Test]
        public void ADevourRecordNamesADroneOrAContactTarget()
        {
            var pair = new NetPair();
            var torpedo = AddBullet(pair.A, 20002, Center, 1, Torpedo, owner: NetPair.OwnerA);
            var battle = pair.A.Battle.Setup.BattleId;
            Assert.IsFalse(pair.A.Battle.Submit(new InboundHit(NetPair.OwnerB, new ResolvedHit(battle, pair.A.Tick,
                new EntityId(20001), NetPair.OwnerB, 0, torpedo, NetPair.OwnerA, 0, HitContactState.Start,
                HitImpactKind.Energy, 0f, 1, targetIsBullet: true, effect: HitEffect.Devour))));
            Assert.IsFalse(pair.A.Battle.Submit(new InboundHit(NetPair.OwnerB, new ResolvedHit(battle, pair.A.Tick,
                new EntityId(20001), NetPair.OwnerB, 0, pair.A.Entity(101), NetPair.OwnerA, 0, HitContactState.Start,
                HitImpactKind.Energy, 0f, 1, effect: HitEffect.Devour))));
        }

        private static EntityId AddBullet(Driver driver, ulong id, Vec2 position, int side, BulletDefinition definition,
            EntityId ship = default, Vec2 velocity = default, float angle = 0f, int owner = 0)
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
            bullet.Owner = owner;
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
