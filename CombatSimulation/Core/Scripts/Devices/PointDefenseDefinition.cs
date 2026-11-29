using System;

namespace CombatSimulation.Core
{
    // Point defense: disarm enemy projectiles and apply energy damage to enemy drones.
    public sealed class PointDefenseDefinition : DeviceDefinition
    {
        public PointDefenseDefinition(float radius, float cooldown, float energyCost, float droneDamage = 0f,
            int damageType = LegacyDamageModel.Energy)
        {
            if (!(radius > 0f) || float.IsInfinity(radius))
                throw new ArgumentOutOfRangeException(nameof(radius));
            if (!(cooldown >= 0f) || float.IsInfinity(cooldown))
                throw new ArgumentOutOfRangeException(nameof(cooldown));
            if (!(energyCost >= 0f) || float.IsInfinity(energyCost))
                throw new ArgumentOutOfRangeException(nameof(energyCost));
            if (!(droneDamage >= 0f) || float.IsInfinity(droneDamage))
                throw new ArgumentOutOfRangeException(nameof(droneDamage));
            DamageTypeTable.ValidateIndex(damageType, nameof(damageType));

            Radius = radius;
            Cooldown = cooldown;
            EnergyCost = energyCost;
            DroneDamage = droneDamage;
            DamageType = damageType;
            QueryCooldownTicks = TickTime.After(cooldown);
            ActivationCooldownTicks = TickTime.AtLeast(cooldown);
        }

        public float Radius { get; }
        public float Cooldown { get; }
        // Paid once on activation and once for each accepted zap.
        public float EnergyCost { get; }
        // Damage of DamageType: shield, then armor. It does not drain the target's energy resource.
        public float DroneDamage { get; }

        // An index into the battle's damage type table. Legacy PointDefenseCollisionAction deals energy damage.
        public int DamageType { get; }
        public int QueryCooldownTicks { get; }
        public int ActivationCooldownTicks { get; }

        internal override void Validate(int barrelCount) { }
        internal override ShipDevice CreateDevice(int index) => new PointDefenseDevice(this, index);
    }
}
