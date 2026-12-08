using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    public readonly struct ResourceState
    {
        public readonly float Value;

        // Zero means the ship has no such resource.
        public readonly float Max;

        public ResourceState(float value, float max)
        {
            Value = value;
            Max = max;
        }

        public bool Exists => Max > 0f;
    }

    // One ship at the end of a completed tick. A value copy: it never refers to core state.
    public readonly struct ShipState
    {
        public readonly EntityId Id;
        public readonly UnitId UnitId;
        // Drones have no roster slot. BayKey identifies their persistent owner instead.
        public readonly DroneBayKey? BayKey;
        public readonly EntityId MothershipId;
        public readonly EntityId? MothershipOverride;
        public bool IsDrone => BayKey.HasValue;

        // A decoy: no slot, no bay and no pilot. Life is legacy View.Life, 1 at its spawn and 0 at its expiry; 1 for
        // every other ship.
        public readonly bool IsDecoy;
        public readonly float Life;
        public readonly int Side;
        // Hostility. A side's ships start with Allegiances.OfSide; a drone can change it.
        public readonly Allegiance Allegiance;
        public readonly int Owner;
        public readonly ShipDefinition Definition;
        public readonly TargetPriority TargetPriority;

        // Canonical torus coordinates and radians.
        public readonly Vec2 Position;
        public readonly float Angle;
        public readonly Vec2 LinearVelocity;
        public readonly float AngularVelocity;

        public readonly ResourceState Armor;
        public readonly ResourceState Shield;
        public readonly ResourceState Energy;

        // Controls in force: the last applied frame.
        public readonly float Throttle;
        public readonly bool HasCourse;
        public readonly float Course;
        public readonly ulong Systems;

        // The absolute tick at which the retreat completes, or -1 without a retreat.
        public readonly long RetreatCompletionTick;

        // The status of the tick's running device uses.
        public readonly ShipStatusFlags Status;

        // The share from 0 to 1 by which the view moves the ship colour to its device colour.
        public readonly float Tint;

        // The resistance share of the tick's device statuses (ShipStatus.ResistanceShare), for the HUD.
        public readonly float ResistanceShare;

        // The last ship, tail segment, repair bot or asteroid the hull touched, and whether it still touches it (legacy
        // Collider.LastCollision and ActiveCollision). The entity may have left the battle.
        public readonly EntityId LastBodyContact;
        public readonly bool TouchesLastBodyContact;

        // The first of this ship's Definition.Devices.Count entries in the snapshot's device buffer.
        internal readonly int DeviceStart;
        internal readonly int BarrelStart;
        internal readonly int SatelliteStart;

        internal ShipState(ShipEntity ship, PhysicsWorld world, int deviceStart, int barrelStart = 0, int satelliteStart = 0,
            long tick = 0)
        {
            Id = ship.Id;
            UnitId = ship.Slot?.UnitId ?? default;
            BayKey = ship.Bay?.Key;
            IsDecoy = ship.IsDecoy;
            Life = ship.IsDecoy ? ship.Decoy.Life(tick) : 1f;
            MothershipId = ship.MothershipId;
            MothershipOverride = ship.MothershipOverride;
            Side = ship.Side;
            Allegiance = ship.Allegiance;
            Owner = ship.Owner;
            Definition = ship.Definition;
            TargetPriority = ship.TargetPriority;
            Position = world.GetPosition(ship.Body);
            Angle = world.GetAngle(ship.Body);
            LinearVelocity = world.GetLinearVelocity(ship.Body);
            AngularVelocity = world.GetAngularVelocity(ship.Body);
            Armor = new ResourceState(ship.Armor.Value, ship.Armor.Max);
            Shield = new ResourceState(ship.Shield.Value, ship.Shield.Max);
            Energy = new ResourceState(ship.Energy.Value, ship.Energy.Max);
            Throttle = ship.Throttle;
            HasCourse = ship.HasCourse;
            Course = ship.Course;
            Systems = ship.Systems;
            RetreatCompletionTick = ship.RetreatCompletionTick;
            Status = ship.Status;
            Tint = ship.Tint;
            ResistanceShare = ship.ResistanceShare;
            LastBodyContact = ship.LastBodyContact;
            TouchesLastBodyContact = ship.TouchesLastBodyContact;
            DeviceStart = deviceStart;
            BarrelStart = barrelStart;
            SatelliteStart = satelliteStart;
        }

        public bool IsRetreating => RetreatCompletionTick != ShipEntity.NoRetreat;
    }

    // One projectile or beam at the end of a completed tick. A value copy.
    public readonly struct BulletState
    {
        public readonly EntityId Id;
        public readonly EntityId ParentId;
        public readonly int Side;
        public readonly Allegiance Allegiance;
        public readonly int Owner;
        // Exactly one definition is set: Definition for a projectile, BeamDefinition for a beam.
        public readonly BulletDefinition Definition;
        public readonly BeamDefinition BeamDefinition;
        public bool IsBeam => BeamDefinition != null;

        // Beams: the ray endpoint and selected entity, or no entity at full range. Position is the muzzle after the
        // step; a ray without a hit moves its endpoint with it (BeamQueries.Drawn). A beam bolt:
        // the end of this tick's ray from the bolt's pose, at its first hit for a ray without pass-through.
        public readonly Vec2 BeamEndPoint;
        public readonly EntityId BeamTargetId;
        // A stuck hook or mine; null while free. AI reads this without accessing physics.
        public readonly EntityId AttachedTargetId;
        public bool HasRay => IsBeam || Definition.IsBeamBolt;

        // Canonical torus coordinates and radians.
        public readonly Vec2 Position;
        public readonly float Angle;
        public readonly Vec2 LinearVelocity;

        // The last tick a projectile flies in. Beams have device-owned lifetime and use long.MaxValue.
        public readonly long ExpiryTick;

        // An aura's share of its full size in this tick (legacy AuraController power); 1 otherwise.
        public readonly float AuraPower;
        // Absolute arc scale, shared by the collider and view; zero for other bullets.
        public readonly float WaveScale;
        // A Parametric bullet's size factor (legacy body scale x Size(t)): negative mirrors it, 0 while it has no
        // contacts; 1 for other bullets.
        public readonly float SizeFactor;

        // A damage zone of BattleSetup.Zones (exploration objects): its ZoneSetup.Tag. It has no parent and never expires.
        public readonly long ZoneTag;
        public bool IsZone => Definition != null && Definition.IsZone;

        internal BulletState(in BulletEntity bullet, Battle battle, PhysicsWorld world)
        {
            Id = bullet.Id;
            ZoneTag = bullet.ZoneTag;
            ParentId = bullet.ParentId;
            Side = bullet.Side;
            Allegiance = bullet.Allegiance;
            Owner = bullet.Owner;
            Definition = bullet.Definition;
            BeamDefinition = bullet.BeamDefinition;
            BeamTargetId = bullet.IsBeam ? bullet.TargetId : default;
            AttachedTargetId = bullet.Stuck ? bullet.TargetId : default;
            Angle = bullet.IsBeam ? bullet.BeamAngle : world.GetBulletRotation(bullet.Body).Angle;
            if (bullet.IsBeam)
            {
                BeamQueries.Drawn(battle, bullet, out Position, out BeamEndPoint);
            }
            else
            {
                Position = world.GetBulletPosition(bullet.Body);
                if (bullet.Definition.IsBeamBolt)
                {
                    var heading = world.GetBulletRotation(bullet.Body);
                    BeamEndPoint = world.Torus.Wrap(Position + bullet.RayLength * new Vec2(heading.C, heading.S));
                }
                else
                    BeamEndPoint = default;
            }
            LinearVelocity = bullet.IsBeam ? Vec2.Zero : world.GetBulletVelocity(bullet.Body);
            ExpiryTick = bullet.ExpiryTick;
            AuraPower = Auras.Power(bullet);
            WaveScale = bullet.WaveScale;
            SizeFactor = bullet.Definition != null && bullet.Definition.IsParametric ? bullet.SizeFactor : 1f;
        }
    }

    // One roster slot at the end of a completed tick.
    public readonly struct UnitState
    {
        public readonly UnitId UnitId;
        public readonly int Side;
        public readonly int Owner;
        public readonly UnitStatus Status;
        public readonly uint DeploymentCount;

        // Battle-wide order of the last deployment. Zero: never deployed.
        public readonly long DeploymentOrder;

        public readonly int Revision;

        // Null unless the slot is Active.
        public readonly EntityId ActiveEntity;

        // Retained from the last retreat.
        public readonly float ArmorDeficit;
        public readonly float ShieldDeficit;

        // The share of the slot's armor that is lost (a participation fact): 1 when destroyed, the armor deficit over
        // the maximum while active or after a retreat, 0 when never deployed. A consumer reads it from the snapshot of
        // a Retreated or Killed transition and of the result; the tick's roster updates are applied.
        public readonly float DamageFraction;

        // What the unit did so far (PerformanceLedger).
        public readonly UnitPerformance Performance;

        // ModeContext.SetNoDamage.
        public readonly bool NoDamage;

        // ModeContext.SetCollector.
        public readonly PickupCollector Collector;

        // ModeContext.SetStartEnergy.
        public readonly float StartEnergy;

        internal UnitState(Unit slot)
        {
            UnitId = slot.UnitId;
            Side = slot.Side;
            Owner = slot.Owner;
            Status = slot.Status;
            DeploymentCount = slot.DeploymentCount;
            DeploymentOrder = slot.DeploymentOrder;
            Revision = slot.Revision;
            ActiveEntity = slot.ActiveShip?.Id ?? default;
            ArmorDeficit = slot.ArmorDeficit;
            ShieldDeficit = slot.ShieldDeficit;
            DamageFraction = slot.OwnerDamageFraction ?? GetDamageFraction(slot);
            Performance = slot.Performance;
            NoDamage = slot.NoDamage;
            Collector = slot.Collector;
            StartEnergy = slot.StartEnergy;
        }

        private static float GetDamageFraction(Unit slot)
        {
            if (slot.Status == UnitStatus.Destroyed) return 1f;

            var ship = slot.ActiveShip;
            if (ship != null) return ship.Armor.Deficit / ship.Armor.Max;

            return slot.ArmorDeficit / slot.Setup.Ship.Armor;
        }
    }
}
