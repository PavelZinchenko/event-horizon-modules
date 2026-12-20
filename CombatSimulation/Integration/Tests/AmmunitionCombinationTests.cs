using System;
using System.Collections.Generic;
using System.Linq;
using Combat.Integration.Core;
using CombatSimulation.Core;
using CombatSimulation.Modes;
using CombatSimulation.Physics;
using Constructor;
using GameDatabase;
using GameDatabase.DataModel;
using GameDatabase.Enums;
using GameDatabase.Model;
using GameDatabase.Serializable;
using GameDatabase.Storage;
using NUnit.Framework;

namespace Combat.Integration.Tests
{
    // Combination tests of new-format ammunition (docs/combat_simulator/core_weapons.md, "Combination tests"). The
    // generator builds records from every impact type with every effect kind (one entry, two entries of the kind, and
    // the kind beside damage), and from every trigger condition with every trigger effect, on projectile, area, shot
    // beam and continuous beam bodies. Each record goes through CoreWeaponMapper: a CoreGap reason that is not a known
    // gap fails; a DataError (an effect that acts on nothing, such as IgnoreShield alone) or an Intended reason passes.
    // Each mapped weapon fires in a short local battle at a ship, its drone and its missiles; an exception or a core
    // defect (Battle.ThrowOnDefect) fails.
    public class AmmunitionCombinationTests
    {
        // Gaps that the core does not cover yet; the mapper names each, and the case passes.
        private static readonly string[] KnownGaps =
        {
            // A beam only takes damage over time; a shot beam also hits all targets once.
            "beam with impact",
        };

        private const int FirstId = 900000;
        private const int ChildId = FirstId - 1;
        private const int CommonWeaponId = FirstId - 2;
        private const int ContinuousWeaponId = FirstId - 3;
        // Legacy prefab records: PlasmaBolt and LaserBeam.
        private const int ProjectilePrefab = 1;
        private const int BeamPrefab = 2;

        public enum Body
        {
            Projectile,
            Area,
            ShotBeam,
            ContinuousBeam,
        }

        // One record: a body, an impact, its effects and at most one trigger.
        public sealed class Combination
        {
            public Body Body;
            public BulletImpactType Impact;
            public ImpactEffectType[] Effects;
            public BulletTriggerCondition Condition;
            public BulletEffectType Trigger;
            public int Id;

            public override string ToString() => $"{Body} {Impact} [{string.Join(", ", Effects)}]" +
                (Trigger == BulletEffectType.None ? "" : $" {Trigger} on {Condition}");
        }

        public static IEnumerable<Combination> Combinations()
        {
            var id = FirstId;
            var kinds = (ImpactEffectType[])Enum.GetValues(typeof(ImpactEffectType));
            foreach (Body body in Enum.GetValues(typeof(Body)))
            foreach (BulletImpactType impact in Enum.GetValues(typeof(BulletImpactType)))
            {
                foreach (var kind in kinds)
                {
                    yield return new Combination { Body = body, Impact = impact, Effects = new[] { kind }, Id = id++ };
                    yield return new Combination { Body = body, Impact = impact, Effects = new[] { kind, kind }, Id = id++ };
                    if (kind != ImpactEffectType.Damage)
                        yield return new Combination
                            { Body = body, Impact = impact, Effects = new[] { ImpactEffectType.Damage, kind }, Id = id++ };
                }

                foreach (BulletTriggerCondition condition in Enum.GetValues(typeof(BulletTriggerCondition)))
                {
                    if (condition == BulletTriggerCondition.Undefined) continue;
                    foreach (var trigger in new[] { BulletEffectType.SpawnBullet, BulletEffectType.Detonate, BulletEffectType.GravityField })
                        yield return new Combination
                        {
                            Body = body, Impact = impact, Effects = new[] { ImpactEffectType.Damage }, Condition = condition,
                            Trigger = trigger, Id = id++,
                        };
                }
            }
        }

        private static GameDatabase.Database _database;
        private static readonly IJsonSerializer Serializer = new NewtonJsonSerializer();

        [OneTimeSetUp]
        public void LoadDatabase()
        {
            _database = UnityDatabaseFactory.Create();
            _database.LoadDefault();
        }

        [TestCaseSource(nameof(Combinations))]
        public void TheCoreMapsAndRunsTheCombination(Combination combination) => Check(_database, combination);

        // The check of one combination, without Unity: the caller loads the database.
        public static void Check(GameDatabase.Database database, Combination combination)
        {
            var weapon = Load(database, combination);
            var device = CoreWeaponMapper.Map(weapon, 0, 1f, out var reason);
            if (reason != null)
            {
                if (reason.Kind == InertKind.CoreGap && !KnownGaps.Any(gap => reason.Text.StartsWith(gap, StringComparison.Ordinal)))
                    Assert.Fail($"{reason.Kind}: {reason.Text}");
                Assert.Pass($"{reason.Kind}: {reason.Text}");
            }

            Assert.IsNotNull(device);
            Fight(device, combination.Body == Body.ContinuousBeam);
        }

        // The records of one combination, added to the loaded database: the child, two weapons and the ammunition.
        private static WeaponData Load(GameDatabase.Database database, Combination combination)
        {
            var content = new DatabaseContent(Serializer, null);
            Add(content, new AmmunitionSerializable
            {
                ItemType = ItemType.Ammunition,
                Id = ChildId,
                Body = new BulletBodySerializable { Size = 0.5f, Velocity = 20f, Range = 5f, BulletPrefab = ProjectilePrefab },
                Controller = new BulletControllerSerializable { Type = BulletControllerType.Projectile },
                Effects = new[] { new ImpactEffectSerializable { Type = ImpactEffectType.Damage, Power = 1f } },
            });
            Add(content, new WeaponSerializable { ItemType = ItemType.Weapon, Id = CommonWeaponId, WeaponClass = WeaponClass.Common, FireRate = 5f });
            Add(content, new WeaponSerializable { ItemType = ItemType.Weapon, Id = ContinuousWeaponId, WeaponClass = WeaponClass.Continuous, FireRate = 1f });
            Add(content, Ammunition(combination));
            GameDatabase.Database.Loader.Load(database, content);

            var weaponId = combination.Body == Body.ContinuousBeam ? ContinuousWeaponId : CommonWeaponId;
            return new WeaponData(database.GetWeapon(new ItemId<Weapon>(weaponId)),
                database.GetAmmunition(new ItemId<Ammunition>(combination.Id)));
        }

        private static void Add<T>(DatabaseContent content, T item) where T : SerializableItem =>
            content.LoadJson($"{item.ItemType}_{item.Id}", Serializer.ToJson(item));

        private static AmmunitionSerializable Ammunition(Combination combination)
        {
            var beam = combination.Body == Body.ShotBeam || combination.Body == Body.ContinuousBeam;
            var body = combination.Body switch
            {
                Body.Projectile => new BulletBodySerializable { Size = 0.5f, Velocity = 20f, Range = 15f, BulletPrefab = ProjectilePrefab },
                // Legacy area bullet: no prefab, no speed; it lives its lifetime at the muzzle.
                Body.Area => new BulletBodySerializable { Size = 4f, Lifetime = 0.3f, AiBulletBehavior = AiBulletBehavior.AreaOfEffect },
                _ => new BulletBodySerializable
                {
                    Size = 1f, Range = 15f, Lifetime = 0.2f, AttachedToParent = true, BulletPrefab = BeamPrefab,
                    AiBulletBehavior = AiBulletBehavior.Beam,
                },
            };
            body.EnergyCost = 1f;
            body.CanBeDisarmed = true;
            body.HitPoints = combination.Body == Body.Projectile ? 5 : 0;

            var triggers = new List<BulletTriggerSerializable>();
            switch (combination.Trigger)
            {
                case BulletEffectType.SpawnBullet:
                    triggers.Add(new BulletTriggerSerializable
                    {
                        Condition = combination.Condition, EffectType = BulletEffectType.SpawnBullet, Ammunition = ChildId,
                        Quantity = 3, Cooldown = 0.1f, MaxNestingLevel = 1,
                        Rotation = "RANDOM(0, 120) + RANDOM(0, 120)", OffsetX = "RANDOM_INT(0, 2)",
                    });
                    break;
                case BulletEffectType.Detonate:
                    triggers.Add(new BulletTriggerSerializable { Condition = combination.Condition, EffectType = BulletEffectType.Detonate });
                    break;
                case BulletEffectType.GravityField:
                    triggers.Add(new BulletTriggerSerializable
                    {
                        Condition = combination.Condition, EffectType = BulletEffectType.GravityField, Size = 5f,
                        PowerMultiplier = 10f, Cooldown = 0.1f,
                    });
                    break;
            }

            return new AmmunitionSerializable
            {
                ItemType = ItemType.Ammunition,
                Id = combination.Id,
                Body = body,
                Controller = new BulletControllerSerializable { Type = beam ? BulletControllerType.Beam : BulletControllerType.Projectile },
                Triggers = triggers.ToArray(),
                ImpactType = combination.Impact,
                Effects = combination.Effects.Select(type => new ImpactEffectSerializable
                {
                    Type = type, DamageType = DamageType.Energy, Power = 10f, Factor = 0.5f,
                }).ToArray(),
            };
        }

        // The shooter fires for 1 s and then holds still for 1 s. The target, 12 units ahead, launches a drone that waits
        // between them, and fires missiles back.
        private static void Fight(DeviceDefinition device, bool continuous)
        {
            var shooter = new ShipDefinition(1f, 1f, Engine, 1000f, new ResourceDefinition(100f), new ResourceDefinition(10000f, 100f),
                barrels: new[] { new BarrelDefinition(new Vec2(1f, 0f)) }, devices: new[] { device });
            var drone = new ShipDefinition(0.5f, 1f, Engine, 100f, new ResourceDefinition(0f), new ResourceDefinition(100f));
            var missile = new BulletDefinition(0.2f, 15f, 30f, 8f, inertia: 0.1f, hitPoints: 2f, homing: true,
                startingVelocityMultiplier: 0.1f);
            var target = new ShipDefinition(1f, 1f, Engine, 100000f, new ResourceDefinition(100f), new ResourceDefinition(10000f, 100f),
                barrels: new[] { new BarrelDefinition(new Vec2(1f, 0f)) },
                devices: new DeviceDefinition[] { new DroneBayDefinition(1, 1f, drone), new CannonDefinition(0, 0.5f, 1f, 0f, missile) });
            var battle = new Battle(new BattleSetup(new BattleId(1), 7, new List<UnitSetup>
            {
                new UnitSetup(new UnitId(1), 0, shooter),
                new UnitSetup(new UnitId(101), 1, target),
            }, rules: RosterRules.Default)) { ThrowOnDefect = true };

            ulong command = 1;
            battle.Submit(UnitCommand.Deploy(battle.BattleId, command++, battle.Tick, new UnitId(1)));
            battle.Submit(UnitCommand.Deploy(battle.BattleId, command++, battle.Tick, new UnitId(101)));
            battle.Step();
            Place(battle, 1, new Vec2(50f, 50f), 0f);
            Place(battle, 101, new Vec2(62f, 50f), (float)Math.PI);

            var shooterId = battle.Units.Find(new UnitId(1)).ActiveShip.Id;
            var targetId = battle.Units.Find(new UnitId(101)).ActiveShip.Id;
            battle.Submit(ControlFrame.Create(battle.BattleId, command++, battle.Tick, targetId, null, 0f, 3));
            var shots = 0;
            for (var i = 0; i < 100; ++i)
            {
                if (i == 25)
                    foreach (var ship in battle.Snapshot.Ships.ToArray().Where(s => s.IsDrone))
                        battle.World.SetPose(battle.FindShip(ship.Id).Body, new Vec2(56f, 51f), 0f);
                if (i == 30 || i == 0)
                    battle.Submit(ControlFrame.Create(battle.BattleId, command++, battle.Tick, shooterId, null, 0f, 1));
                if (i == 50 && continuous)
                    battle.Submit(ControlFrame.Create(battle.BattleId, command++, battle.Tick, shooterId, null, 0f, 0));
                battle.Step();
                shots += battle.Snapshot.Events.ToArray().Count(e => e.Kind == BattleEventKind.Spawn && e.IsBullet &&
                    e.ParentId == shooterId);
            }

            Assert.Greater(shots, 0, "The weapon never fired.");
        }

        private static readonly EngineDefinition Engine = new EngineDefinition(0f, 0f, 0f, 0f);

        private static void Place(Battle battle, uint rosterId, Vec2 position, float angle)
        {
            var body = battle.Units.Find(new UnitId(rosterId)).ActiveShip.Body;
            battle.World.SetPose(body, position, angle);
            battle.World.SetLinearVelocity(body, Vec2.Zero);
            battle.World.SetAngularVelocity(body, 0f);
        }

        private sealed class WeaponData : IWeaponData
        {
            public WeaponData(Weapon weapon, Ammunition ammunition)
            {
                Weapon = weapon;
                Ammunition = ammunition;
            }

            public Weapon Weapon { get; }
            public Ammunition Ammunition { get; }
            public WeaponStatModifier Stats => default;
            public int KeyBinding => 0;
        }
    }
}
