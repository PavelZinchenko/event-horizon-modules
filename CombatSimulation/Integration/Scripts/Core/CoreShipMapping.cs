using System.Collections.Generic;
using CombatSimulation.Ai;
using CombatSimulation.Core;
using Constructor;
using Constructor.Model;
using GameDatabase.DataModel;
using GameDatabase.Model;

namespace Combat.Integration.Core
{
    // The facts about one mapped ship that stay outside the core: legacy key bindings, button icons, activation costs
    // and the inert devices, the model the views draw, the AI side table and the pilot choice. Every list is in device
    // order.
    public sealed class CoreShipMapping
    {
        public CoreShipMapping(string name, ShipDefinition definition, IReadOnlyList<CoreDeviceInfo> devices,
            SpriteId modelImage, float modelScale, AiShipProfile ai, BehaviorTreeModel aiTree, float droneRange, bool hasAutopilot,
            ColorData? tintColor = null, bool isClone = false, IReadOnlyList<CoreTurretSource> turrets = null,
            IReadOnlyList<CoreSatelliteSource> satellites = null, CoreShipLookSource look = null,
            IReadOnlyList<CoreDeviceViewSource> deviceViews = null)
        {
            Name = name;
            Definition = definition;
            Devices = devices;
            ModelImage = modelImage;
            ModelScale = modelScale;
            Ai = ai;
            AiTree = aiTree;
            DroneRange = droneRange;
            HasAutopilot = hasAutopilot;
            TintColor = tintColor;
            IsClone = isClone;
            Turrets = turrets ?? System.Array.Empty<CoreTurretSource>();
            Satellites = satellites ?? System.Array.Empty<CoreSatelliteSource>();
            Look = look;
            DeviceViews = deviceViews ?? System.Array.Empty<CoreDeviceViewSource>();
        }

        // For logs and reports: "ship", "drone" or "clone" and the legacy ship ID.
        public string Name { get; }

        public ShipDefinition Definition { get; }
        public IReadOnlyList<CoreDeviceInfo> Devices { get; }

        public SpriteId ModelImage { get; }
        public float ModelScale { get; }

        public AiShipProfile Ai { get; }

        // A ship: its own tree (CustomAi), null for the default of its kind. A drone: the tree its bay selects, null
        // for none. A clone: its own tree, else the CombatSettings clone tree.
        public BehaviorTreeModel AiTree { get; }

        // A drone: its bay range (legacy AiSettings.ForDrone). 0 for a ship.
        public float DroneRange { get; }

        // Legacy Stats.Autopilot: a player ship also runs the autopilot tree.
        public bool HasAutopilot { get; }

        // The colour ShipState.Tint moves the ship to: the first detonator's, ghost's or fortification's; null without
        // one.
        public ColorData? TintColor { get; }

        // The clone a clonning center launches: a drone in the core that flies with the clone tree.
        public bool IsClone { get; }
        public IReadOnlyList<CoreTurretSource> Turrets { get; }

        // In ShipDefinition.Satellites order.
        public IReadOnlyList<CoreSatelliteSource> Satellites { get; }

        // What the ship view draws besides the model.
        public CoreShipLookSource Look { get; }

        // The database source of each device's sounds and effects, in device order; a null entry has none.
        public IReadOnlyList<CoreDeviceViewSource> DeviceViews { get; }
    }

    // Where one device's sounds and effects come from: a weapon on its barrel, a device, or a drone bay. The ship's
    // model scale sizes the legacy device effects.
    public sealed class CoreDeviceViewSource
    {
        public CoreDeviceViewSource(IWeaponData weapon, int barrel)
        {
            Weapon = weapon;
            Barrel = barrel;
        }

        public CoreDeviceViewSource(DeviceStats device) => Device = device;
        public CoreDeviceViewSource(DroneBayStats droneBay) => DroneBay = droneBay;

        public IWeaponData Weapon { get; }
        public int Barrel { get; } = -1;
        public DeviceStats? Device { get; }
        public DroneBayStats? DroneBay { get; }
    }

    // Legacy ShipFactory.CreateShip's view parts: the colour schemes, the engines, the shield outline, the explosion by
    // the legacy rule (CreateDestructionEffect) and the wreck. Explosion is null for the legacy obsolete explosion; its
    // sound is then the hard-coded one.
    public sealed class CoreShipLookSource
    {
        public CoreShipLookSource(ColorScheme shipColor, ColorScheme turretColor, ColorData engineColor,
            IReadOnlyList<Engine> engines, bool hasShield, bool isDrone, VisualEffect explosion, AudioClipId explosionSound,
            bool leavesWreck, bool hasShadow = true)
        {
            ShipColor = shipColor;
            TurretColor = turretColor;
            EngineColor = engineColor;
            Engines = engines;
            HasShield = hasShield;
            IsDrone = isDrone;
            Explosion = explosion;
            ExplosionSound = explosionSound;
            LeavesWreck = leavesWreck;
            HasShadow = hasShadow;
        }

        public ColorScheme ShipColor { get; }
        public ColorScheme TurretColor { get; }
        public ColorData EngineColor { get; }
        public IReadOnlyList<Engine> Engines { get; }
        public bool HasShield { get; }

        // Drones and clones (legacy motherShip != null).
        public bool IsDrone { get; }
        public VisualEffect Explosion { get; }
        public AudioClipId ExplosionSound { get; }
        public bool LeavesWreck { get; }

        // A stationary ship has no shadow (legacy CreateTurret made none; the legacy hive had one, the core hive has
        // none); every other ship and drone has one when the scene draws shadows
        // (docs/combat_simulator/unity_integration.md, "Views").
        public bool HasShadow { get; }
    }

    // What a bullet or beam view needs from the database. Prefab is null when the ammunition has no BulletPrefab
    // record. ParentColor is legacy BulletStats.Color: the weapon's colour, else the body's. Ammunition gives the sound
    // and effect triggers; null for a bullet of no ammunition record (the detonator explosion). Explosion is the
    // detonator's Device.VisualEffect record, else null.
    public readonly struct CoreBulletSource
    {
        public CoreBulletSource(BulletPrefab prefab, float bodySize, ColorData parentColor, Ammunition ammunition,
            VisualEffect explosion = null)
        {
            Prefab = prefab;
            BodySize = bodySize;
            ParentColor = parentColor;
            Ammunition = ammunition;
            Explosion = explosion;
        }

        public readonly BulletPrefab Prefab;
        public readonly float BodySize;
        public readonly ColorData ParentColor;
        public readonly Ammunition Ammunition;
        public readonly VisualEffect Explosion;
    }

    public readonly struct CoreTurretSource
    {
        public readonly int Barrel;
        public readonly SpriteId Image;
        public readonly float Size;
        public readonly ColorData Color;
        public CoreTurretSource(int barrel, SpriteId image, float size, ColorData color)
        { Barrel = barrel; Image = image; Size = size; Color = color; }
    }

    // Legacy SatelliteFactory.CreateEnergyShield and CreateFrontalShield. Prefab is the energy shield's database record
    // (a sprite or a ring) or the frontal shield's (a ColliderSpriteObject); null draws the EnergyShield or
    // FrontalShield prefab as it is. Size is the drawn width; the offset is in the ship frame.
    public readonly struct CoreShieldLook
    {
        public readonly bool IsFrontal;
        public readonly GameObjectPrefab Prefab;
        public readonly float Size, OffsetX, OffsetY;
        public readonly ColorData Color;
        public readonly float IdleOpacity;
        public CoreShieldLook(bool isFrontal, GameObjectPrefab prefab, float size, float offsetX, float offsetY, ColorData color,
            float idleOpacity)
        {
            IsFrontal = isFrontal;
            Prefab = prefab;
            Size = size;
            OffsetX = offsetX;
            OffsetY = offsetY;
            Color = color;
            IdleOpacity = idleOpacity;
        }
    }

    // Legacy DeviceFactory for WormTailV2: the database record on the WormSegment prefab, else the WormSegment2 prefab
    // for that ObjectPrefab, else the WormSegment prefab as it is.
    public readonly struct CoreSegmentSource
    {
        public readonly bool IsSegment2;
        public readonly GameObjectPrefab_WormTailSegment Record;
        public CoreSegmentSource(bool isSegment2, GameObjectPrefab_WormTailSegment record)
        {
            IsSegment2 = isSegment2;
            Record = record;
        }
    }

    // Legacy SatelliteFactory: the satellite sprite at its model scale.
    public readonly struct CoreSatelliteSource
    {
        public readonly SpriteId Image;
        public readonly float Scale;
        public CoreSatelliteSource(SpriteId image, float scale) { Image = image; Scale = scale; }
    }

    public readonly struct CoreDeviceInfo
    {
        public CoreDeviceInfo(string name, int keyBinding, SpriteId icon, float activationCost, InertReason inertReason,
            bool releaseImmediately = false)
        {
            Name = name;
            KeyBinding = keyBinding;
            Icon = icon;
            ActivationCost = activationCost;
            InertReason = inertReason;
            ReleaseImmediately = releaseImmediately;
        }

        public readonly string Name;

        // Legacy ActivationType.ValidateKey result. Below 0: the pilot uses the device by the energy rule
        // (CoreAutoActivation); otherwise the key group of the HUD and the keyboard.
        public readonly int KeyBinding;

        public readonly SpriteId Icon;

        // Legacy ISystem.ActivationCost, for the automatic use rule.
        public readonly float ActivationCost;

        // Not null for an inert device.
        public readonly InertReason InertReason;

        // Legacy ShouReleaseButtonImmediately for this system alone: a button of systems that all have it cannot be
        // locked by a double tap.
        public readonly bool ReleaseImmediately;
        public bool IsInert => InertReason != null;
    }
}
