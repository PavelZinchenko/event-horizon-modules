using System;
using System.Collections.Generic;

namespace CombatSimulation.Core
{
    // Effects of a bullet or beam besides damage and push, as named arguments of the definition constructors: they
    // build the ImpactPayload (AddEntries). The payload holds the effects; its kinds describe each one.
    public readonly struct ImpactEffects
    {
        public ImpactEffects(float energyDrain = 0f, float shieldDrain = 0f, float siphon = 0f,
            float slowDown = 0f, float roll = 0f, float ramp = 0f, float rampTime = 0f, float restore = 0f,
            float lifetimeLoss = 0f, float repair = 0f, float repairDamage = 0f, int repairDamageType = 0,
            float energyRecharge = 0f, float shieldRecharge = 0f, float enemyEnergyDrain = 0f, float enemyShieldDrain = 0f,
            bool ignoreShield = false, float teleport = 0f, bool captureDrones = false, bool driveDronesCrazy = false,
            bool devour = false)
        {
            Validate(energyDrain, nameof(energyDrain));
            Validate(shieldDrain, nameof(shieldDrain));
            Validate(siphon, nameof(siphon));
            Validate(slowDown, nameof(slowDown));
            Validate(roll, nameof(roll));
            Validate(ramp, nameof(ramp));
            Validate(rampTime, nameof(rampTime));
            Validate(restore, nameof(restore));
            Validate(lifetimeLoss, nameof(lifetimeLoss));
            Validate(repair, nameof(repair));
            Validate(repairDamage, nameof(repairDamage));
            Validate(energyRecharge, nameof(energyRecharge));
            Validate(shieldRecharge, nameof(shieldRecharge));
            Validate(enemyEnergyDrain, nameof(enemyEnergyDrain));
            Validate(enemyShieldDrain, nameof(enemyShieldDrain));
            Validate(teleport, nameof(teleport));
            DamageTypeTable.ValidateIndex(repairDamageType, nameof(repairDamageType));
            EnergyDrain = energyDrain;
            ShieldDrain = shieldDrain;
            Siphon = siphon;
            SlowDown = slowDown;
            Roll = roll;
            Ramp = ramp;
            RampTime = rampTime;
            Restore = restore;
            LifetimeLoss = lifetimeLoss;
            Repair = repair;
            RepairDamage = repairDamage;
            RepairDamageType = repairDamageType;
            EnergyRecharge = energyRecharge;
            ShieldRecharge = shieldRecharge;
            EnemyEnergyDrain = enemyEnergyDrain;
            EnemyShieldDrain = enemyShieldDrain;
            IgnoreShield = ignoreShield;
            Teleport = teleport;
            CaptureDrones = captureDrones;
            DriveDronesCrazy = driveDronesCrazy;
            Devour = devour;
        }

        // Legacy DrainEnergyAction: the target's energy falls by it, clamped at 0, and its recharge delay restarts.
        public float EnergyDrain { get; }

        // Legacy DamageShieldAction: the target's shield falls by it before the shield absorbs damage.
        public float ShieldDrain { get; }

        // Only this impact's damage bypasses the shield. Armor resistance and energy absorption still apply.
        public bool IgnoreShield { get; }

        // Raw distance along the target's heading, once per new contact. Never scaled by charge or modifiers.
        // Ships and drones move with their hinge group; destroyable tail segments die instead.
        public float Teleport { get; }

        // Once per new contact, on drones and missiles only. Disabled when the setup has remote owners.
        public bool CaptureDrones { get; }
        public bool DriveDronesCrazy { get; }
        public bool ChangesDroneOwner => CaptureDrones || DriveDronesCrazy;

        // Black hole (docs/combat_simulator/core_weapons.md, "Black hole pull"), once per new contact, bullets only: a
        // drone, decoy, bullet or asteroid dies; a ship and a shield take the damage and the teleport; the parts of a
        // ship (tail segments, repair bots, satellites) take the damage only, without the teleport's destruction of a
        // segment; a starbase or Special ship takes the damage, and then the bullet stops (collapses).
        public bool Devour { get; }

        // Legacy SiphonHitPointsAction Factor, on the first damage effect: the attacker's ship regains that damage x
        // (1 - the target's armor resistance of its type) x Siphon, also while the target's shield absorbs it. Ship and
        // drone targets only.
        public float Siphon { get; }

        // Legacy SlowDownAction: scale velocity and spin by 1 - clamp01(power / sqrt(weight)).
        public float SlowDown { get; }

        // Legacy RollAction: add power / sqrt(weight) x 180 degrees/s in the target's spin direction.
        public float Roll { get; }

        // Legacy ProgressiveDamageAction on a beam: damage per second of the beam's type, x min(1, t / RampTime), t =
        // the time since the contact with the first body on the ray started. The first contact tick deals none; any
        // target takes it.
        public float Ramp { get; }
        public float RampTime { get; }

        // Legacy RestoreLifetime on a bullet: it starts with LifetimeLoss x its lifetime spent (Lifetime.Take(Max x
        // Factor)), and each contact with a ship or drone gives back Restore seconds of it (over time: per second), up
        // to its full lifetime (Lifetime.Restore).
        public float Restore { get; }
        public float LifetimeLoss { get; }

        public bool HasDrain => EnergyDrain > 0f || ShieldDrain > 0f;

        // Repair and recharge choose their branch from the firing ship's allegiance, not the collision filter.
        public float Repair { get; }
        public float RepairDamage { get; }
        public int RepairDamageType { get; }
        public float EnergyRecharge { get; }
        public float ShieldRecharge { get; }
        public float EnemyEnergyDrain { get; }
        public float EnemyShieldDrain { get; }

        // The payload entries of these effects, in the order the core applied them: drains, slow-down, drone owner,
        // roll, teleport, the ramp (of rampDamageType), repair, recharge, restore, shield bypass. The siphon and devour
        // ride on the first damage entry (ImpactPayload.FromScalars).
        internal void AddEntries(List<ImpactEntry> entries, int rampDamageType)
        {
            if (EnergyDrain > 0f) entries.Add(new ImpactEntry(ImpactKind.EnergyDrain, EnergyDrain));
            if (ShieldDrain > 0f) entries.Add(new ImpactEntry(ImpactKind.ShieldDrain, ShieldDrain));
            if (SlowDown > 0f) entries.Add(new ImpactEntry(ImpactKind.SlowDown, SlowDown));
            if (CaptureDrones) entries.Add(new ImpactEntry(ImpactKind.CaptureDrones, 0f));
            if (DriveDronesCrazy) entries.Add(new ImpactEntry(ImpactKind.DriveDronesCrazy, 0f));
            if (Roll > 0f) entries.Add(new ImpactEntry(ImpactKind.Roll, Roll));
            if (Teleport > 0f) entries.Add(new ImpactEntry(ImpactKind.Teleport, Teleport));
            if (Ramp > 0f) entries.Add(new ImpactEntry(ImpactKind.ProgressiveDamage, Ramp, rampDamageType, RampTime));
            if (Repair > 0f || RepairDamage > 0f)
                entries.Add(new ImpactEntry(ImpactKind.Repair, Repair, RepairDamageType, RepairDamage));
            if (EnergyRecharge > 0f || EnemyEnergyDrain > 0f)
                entries.Add(new ImpactEntry(ImpactKind.RechargeEnergy, EnergyRecharge, 0, EnemyEnergyDrain));
            if (ShieldRecharge > 0f || EnemyShieldDrain > 0f)
                entries.Add(new ImpactEntry(ImpactKind.RechargeShield, ShieldRecharge, 0, EnemyShieldDrain));
            if (Restore > 0f || LifetimeLoss > 0f)
                entries.Add(new ImpactEntry(ImpactKind.RestoreLifetime, Restore, 0, LifetimeLoss));
            if (IgnoreShield) entries.Add(new ImpactEntry(ImpactKind.IgnoreShield, 0f));
        }

        private static void Validate(float value, string name)
        {
            if (!(value >= 0f) || float.IsInfinity(value))
                throw new ArgumentOutOfRangeException(name, "An effect must be finite and not negative.");
        }
    }
}
