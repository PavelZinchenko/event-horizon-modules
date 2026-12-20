using System;
using System.Collections.Generic;

namespace CombatSimulation.Core
{
    // An attached ray. Costs and damage are absolute, without database modifiers. A continuous beam (legacy
    // ContinuousCannon) lives while its device holds it. A shot beam (legacy CommonCannon with a beam controller) lives
    // for its lifetime, and the device does not hold it; both forms take the per-tick spread and the tracking of the
    // legacy beam controllers. A charged beam (legacy ChargeableCannon with a beam controller) is a shot beam that
    // fires its charge.
    public sealed class BeamDefinition : DeviceDefinition
    {
        // The damage and effects build the payload (ImpactPayload.FromScalars); with a payload they keep their defaults.
        public BeamDefinition(int barrelIndex, float cooldown, float activationCost, float energyPerSecond,
            float range, float damagePerSecond, int damageType = 0, float spread = 0f, float trackingAngle = 0f,
            ImpactEffects effects = default, bool friendlyFire = false, float scale = 0f, ImpactPayload payload = null,
            IReadOnlyList<BulletTriggerDefinition> triggers = null, bool detonateWhenDestroyed = true)
            : this(barrelIndex, cooldown, activationCost, energyPerSecond, range, spread, trackingAngle, 0f, 0f,
                BuildPayload(payload, damagePerSecond, damageType, effects), null, 1f, friendlyFire, triggers,
                BulletImpact.OverTime, scale, detonateWhenDestroyed)
        {
        }

        private BeamDefinition(int barrelIndex, float cooldown, float activationCost, float energyPerSecond,
            float range, float spread, float trackingAngle, float lifetime, float chargeTime, ImpactPayload payload,
            BeamDefinition uncharged, float charge, bool friendlyFire, IReadOnlyList<BulletTriggerDefinition> triggers,
            BulletImpact impact, float scale, bool detonateWhenDestroyed)
        {
            if (barrelIndex < 0) throw new ArgumentOutOfRangeException(nameof(barrelIndex));
            ValidateAmount(cooldown, nameof(cooldown));
            ValidateAmount(activationCost, nameof(activationCost));
            ValidateAmount(energyPerSecond, nameof(energyPerSecond));
            ValidateAmount(spread, nameof(spread));
            ValidateAmount(scale, nameof(scale));
            ValidateAmount(lifetime, nameof(lifetime));
            ValidateAmount(chargeTime, nameof(chargeTime));
            // Legacy RangeMultiplier is 0 at a charge of 0.1 or less: the beam hits nothing.
            if (!(range > 0f || range == 0f && uncharged != null) || float.IsInfinity(range))
                throw new ArgumentOutOfRangeException(nameof(range));
            if (!(trackingAngle >= 0f) || trackingAngle > (float)Math.PI)
                throw new ArgumentOutOfRangeException(nameof(trackingAngle));
            Payload = payload ?? throw new ArgumentNullException(nameof(payload));
            if (payload.Restore > 0f || payload.LifetimeLoss > 0f)
                throw new ArgumentOutOfRangeException(nameof(payload), "A beam does not restore its lifetime.");

            if (impact != BulletImpact.OverTime && (impact != BulletImpact.AllTargets || lifetime <= 0f))
                throw new ArgumentOutOfRangeException(nameof(impact));
            // Legacy ProgressiveDamageAction acts over time only; the Impulse effect only on a hit.
            if (impact != BulletImpact.OverTime && payload.HasRamp)
                throw new ArgumentException("Only a beam over time takes a progressive ramp.", nameof(payload));
            if (impact == BulletImpact.OverTime && payload.HasMomentum)
                throw new ArgumentException("A beam over time takes no momentum.", nameof(payload));
            var copied = new List<BulletTriggerDefinition>();
            var conditions = BulletTriggerConditions.None;
            if (triggers != null)
                foreach (var trigger in triggers)
                {
                    copied.Add(trigger ?? throw new ArgumentNullException(nameof(triggers)));
                    conditions |= trigger.Conditions;
                    HasFieldTriggers |= trigger.IsField;
                }
            Triggers = copied.AsReadOnly();
            TriggerConditions = conditions;
            DetonateWhenDestroyed = detonateWhenDestroyed;
            Impact = impact;
            BarrelIndex = barrelIndex;
            Cooldown = cooldown;
            CooldownTicks = TickTime.AtLeast(cooldown);
            ActivationCost = activationCost;
            EnergyPerSecond = energyPerSecond;
            Range = range;
            Scale = scale;
            Spread = spread;
            TrackingAngle = trackingAngle;
            FriendlyFire = friendlyFire;
            Lifetime = lifetime;
            LifetimeTicks = lifetime > 0f ? TickTime.After(lifetime) : 0;
            ChargeTime = chargeTime;
            Uncharged = uncharged ?? this;
            Charge = charge;
        }

        // Legacy CommonCannon with a beam controller: one beam per shot for the energy cost; it lives Lifetime seconds.
        public static BeamDefinition Shot(int barrelIndex, float cooldown, float energyCost, float range,
            float damagePerSecond, float lifetime, int damageType = 0, float spread = 0f, float trackingAngle = 0f,
            ImpactEffects effects = default, bool friendlyFire = false, IReadOnlyList<BulletTriggerDefinition> triggers = null,
            BulletImpact impact = BulletImpact.OverTime, float scale = 0f, ImpactPayload payload = null,
            bool detonateWhenDestroyed = true)
        {
            if (!(lifetime > 0f)) throw new ArgumentOutOfRangeException(nameof(lifetime));
            return new BeamDefinition(barrelIndex, cooldown, energyCost, 0f, range, spread, trackingAngle, lifetime, 0f,
                BuildPayload(payload, damagePerSecond, damageType, effects), null, 1f, friendlyFire, triggers, impact, scale,
                detonateWhenDestroyed);
        }

        // Legacy ChargeableCannon with a beam controller: a full charge takes chargeTime seconds (1 / FireRate) and
        // energyCost energy. The beam lives Lifetime seconds at a full charge.
        public static BeamDefinition Charged(int barrelIndex, float chargeTime, float energyCost, float range,
            float damagePerSecond, float lifetime, int damageType = 0, float spread = 0f, float trackingAngle = 0f,
            ImpactEffects effects = default, bool friendlyFire = false, float scale = 0f, ImpactPayload payload = null,
            IReadOnlyList<BulletTriggerDefinition> triggers = null, bool detonateWhenDestroyed = true)
        {
            if (!(chargeTime > 0f) || float.IsInfinity(chargeTime)) throw new ArgumentOutOfRangeException(nameof(chargeTime));
            if (!(lifetime > 0f)) throw new ArgumentOutOfRangeException(nameof(lifetime));
            return new BeamDefinition(barrelIndex, 0f, energyCost, 0f, range, spread, trackingAngle, lifetime, chargeTime,
                BuildPayload(payload, damagePerSecond, damageType, effects), null, 1f, friendlyFire, triggers,
                BulletImpact.OverTime, scale, detonateWhenDestroyed);
        }

        private static ImpactPayload BuildPayload(ImpactPayload payload, float damagePerSecond, int damageType,
            in ImpactEffects effects)
        {
            ValidateAmount(damagePerSecond, nameof(damagePerSecond));
            DamageTypeTable.ValidateIndex(damageType, nameof(damageType));
            if (payload == null)
                return ImpactPayload.FromScalars(damageType, damagePerSecond, false, null, 0f, 0f, 0, 0f, 0f, 0f, effects);
            if (damagePerSecond != 0f || damageType != 0 || !effects.Equals(default(ImpactEffects)))
                throw new ArgumentException("A beam takes a payload or scalar effects, not both.", nameof(payload));
            return payload;
        }

        public int BarrelIndex { get; }
        public float Cooldown { get; }
        public int CooldownTicks { get; }

        // A continuous beam pays it at the start; a shot beam per shot.
        public float ActivationCost { get; }

        // A continuous beam only.
        public float EnergyPerSecond { get; }
        public float Range { get; }

        // Legacy Body.WorldScale of the beam (the ammunition's body size; the ship's scale is not in it): its falloff
        // diameter around the beam origin. 0: no falloff (legacy GetFalloff is 1 without a radius).
        public float Scale { get; }

        public float Falloff(float distance, float targetScale)
        {
            if (!(Scale > 0f)) return 1f;
            var radius = Scale / 2f;
            var value = (radius + targetScale - distance) / radius;
            return value <= 0f ? 0f : value >= 1f ? 1f : value;
        }

        // Legacy weapon Spread in radians: the full angle. Each tick the ray turns from the barrel by a random angle within
        // half of it either way (legacy BeamController), or within all of it either way while a tracking beam touches
        // nothing (legacy LookAtTargetController).
        public float Spread { get; }

        // Legacy BulletController_Beam.TrackingAngle in radians; 0 does not track. A tracking beam points at the target
        // it touched in the previous tick, at most this angle from the barrel.
        public float TrackingAngle { get; }

        // The effects of a contact, in database order: per second for OverTime; per new target for AllTargets.
        public ImpactPayload Payload { get; }
        public bool FriendlyFire { get; }

        // A legacy beam is a bullet, so its triggers take every condition (docs/combat_simulator/core_weapons.md,
        // "Triggers").
        public IReadOnlyList<BulletTriggerDefinition> Triggers { get; }
        public BulletTriggerConditions TriggerConditions { get; }
        // Pull fields at the ray end (PullFields).
        public bool HasFieldTriggers { get; }

        // Legacy Body.DetonateWhenDestroyed: a beam that a Detonate trigger on Hit stops runs its Detonated triggers.
        public bool DetonateWhenDestroyed { get; }
        public BulletImpact Impact { get; }

        // A shot beam's lifetime in seconds; 0 for a continuous beam.
        public float Lifetime { get; }
        public int LifetimeTicks { get; }
        public bool IsShot => LifetimeTicks > 0;

        // A charged beam: the seconds of a full charge; 0 otherwise. A charged beam is a shot beam without a weapon
        // cooldown; ActivationCost is the energy of a full charge.
        public float ChargeTime { get; }
        public bool IsCharged => ChargeTime > 0f;

        // The definition a charge scales, and the charge of this copy (legacy PowerLevel); 1 when uncharged.
        public BeamDefinition Uncharged { get; }
        public float Charge { get; }

        // Legacy BulletStats with PowerLevel c: damage and effect powers x c, range x c (0 at c <= 0.1). The lifetime x
        // (0.5 + 0.5c), as legacy scales the flash of a continuous controller
        // (docs/combat_simulator/behaviour_changes.md, "Charged beam lifetime"). A full charge is the uncharged
        // definition. Each child takes the charge, as a charged bullet's does.
        internal BeamDefinition WithCharge(float charge)
        {
            var beam = Uncharged;
            if (charge >= 1f) return beam;
            var triggers = BulletDefinition.ChargeTriggers(beam.Triggers, charge,
                new Dictionary<BulletDefinition, BulletDefinition>());
            return new BeamDefinition(beam.BarrelIndex, beam.Cooldown, beam.ActivationCost, beam.EnergyPerSecond,
                beam.Range * (charge > 0.1f ? charge : 0f), beam.Spread, beam.TrackingAngle,
                beam.Lifetime * (0.5f + 0.5f * charge), beam.ChargeTime, beam.Payload.WithCharge(charge), beam, charge,
                beam.FriendlyFire, triggers, beam.Impact, beam.Scale * (0.5f + 0.5f * charge), beam.DetonateWhenDestroyed);
        }

        internal override void Validate(int barrelCount)
        {
            if (BarrelIndex >= barrelCount)
                throw new ArgumentOutOfRangeException(nameof(BarrelIndex), $"Beam barrel {BarrelIndex} does not exist.");
        }

        internal override ShipDevice CreateDevice(int index) => new BeamDevice(this, index);

        private static void ValidateAmount(float value, string name)
        {
            if (!(value >= 0f) || float.IsInfinity(value)) throw new ArgumentOutOfRangeException(name);
        }
    }
}
