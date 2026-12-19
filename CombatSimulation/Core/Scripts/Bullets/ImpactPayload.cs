using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Legacy ImpactEffectType. Each entry is one legacy collision action (BulletFactory.CreateCollisionBehaviour).
    public enum ImpactKind : byte
    {
        // Power of DamageType. Falloff: legacy DamageWithFalloff.
        Damage,
        // Power of DamageType. The attacker's ship regains it x (1 - the target's armor resistance of its type) x Factor
        // (legacy SiphonHitPointsAction), also while the target's shield absorbs it. Ship and drone targets only.
        Siphon,
        // Power of DamageType on a ship, a shield or a part of a ship. A drone, a decoy, a bullet or an asteroid dies
        // (docs/combat_simulator/core_weapons.md, "Black hole pull").
        Devour,
        // Legacy ProgressiveDamageAction: Power per second of DamageType, x min(1, t / Factor), t the time since the
        // contact started. The first contact tick deals none. Over time only.
        ProgressiveDamage,
        // Legacy ImpulseAction: a momentum of Power x the attacker's velocity at the contact point, and |momentum| x
        // Factor of DamageType.
        Impulse,
        // Legacy PushAction: Power x the bullet velocity, at the target's origin. Negative pulls.
        Push,
        // Legacy RadialPushAction: Power away from the bullet centre. Negative pulls. Falloff scales it.
        RadialPush,
        // Legacy DrainEnergyAction: the target's energy falls by Power, and its recharge delay restarts.
        EnergyDrain,
        // Legacy DamageShieldAction: the target's shield falls by Power before the shield absorbs damage.
        ShieldDrain,
        // Legacy SlowDownAction: velocity and spin x 1 - clamp01(Power / sqrt(mass)).
        SlowDown,
        // Legacy RollAction: Power / sqrt(mass) x 180 degrees/s in the target's spin direction, on contact entry.
        Roll,
        // Raw distance along the target's heading, on contact entry. Never scaled by charge or modifiers.
        Teleport,
        // Repair and recharge choose their branch from the firing ship's allegiance: Power to a friendly target, Factor
        // to a hostile one. Repair's Factor is damage of DamageType.
        Repair,
        RechargeEnergy,
        RechargeShield,
        // Legacy RestoreLifeAction: each contact with a ship or drone gives the bullet back Power seconds of its
        // lifetime. It starts with Factor x its lifetime spent (Lifetime.Take).
        RestoreLifetime,
        // Once per new contact, on drones and missiles only. Disabled when the setup has remote owners.
        CaptureDrones,
        DriveDronesCrazy,
        // Legacy IgnoreShieldAction: every damage of the payload bypasses the shield. Armor resistance and energy
        // absorption still apply.
        IgnoreShield,
    }

    // One effect of a bullet or beam: legacy ImpactEffect with the modifiers applied.
    public readonly struct ImpactEntry
    {
        public ImpactEntry(ImpactKind kind, float power, int damageType = 0, float factor = 0f, bool falloff = false)
        {
            Kind = kind;
            Power = power;
            DamageType = damageType;
            Factor = factor;
            Falloff = falloff;
        }

        public static ImpactEntry Damage(int damageType, float power, bool falloff = false) =>
            new ImpactEntry(ImpactKind.Damage, power, damageType, 0f, falloff);

        public readonly ImpactKind Kind;
        public readonly float Power;
        public readonly int DamageType;
        public readonly float Factor;
        public readonly bool Falloff;

        // Damage entries that a hit deals at once. The ramp and the momentum damage need the contact's state.
        public bool IsDamage => Kind == ImpactKind.Damage || Kind == ImpactKind.Siphon || Kind == ImpactKind.Devour;

        // The scale of a legacy power level: the momentum follows the body size, teleport and restore read raw
        // powers, and the flags have none. Every other power, and repair's and recharge's hostile amount, x charge.
        internal ImpactEntry WithCharge(float charge)
        {
            switch (Kind)
            {
                case ImpactKind.Impulse:
                    return new ImpactEntry(Kind, Power * (0.5f + 0.5f * charge), DamageType, Factor, Falloff);
                case ImpactKind.Teleport:
                case ImpactKind.RestoreLifetime:
                case ImpactKind.CaptureDrones:
                case ImpactKind.DriveDronesCrazy:
                case ImpactKind.IgnoreShield:
                    return this;
                case ImpactKind.Repair:
                case ImpactKind.RechargeEnergy:
                case ImpactKind.RechargeShield:
                    return new ImpactEntry(Kind, Power * charge, DamageType, Factor * charge, Falloff);
                default:
                    return new ImpactEntry(Kind, Power * charge, DamageType, Factor, Falloff);
            }
        }

        public override string ToString() =>
            $"{Kind} {Power}" + (Factor != 0f ? $" x{Factor}" : "") + (Falloff ? " falloff" : "") + $" type {DamageType}";
    }

    // The effects of a bullet or beam, in database order (legacy action order). Every delivery takes the same payload;
    // ImpactApplier walks it per contact. The summaries serve the stages that look at one effect kind.
    public sealed class ImpactPayload
    {
        public static readonly ImpactPayload Empty = new ImpactPayload(Array.Empty<ImpactEntry>());

        public ImpactPayload(IReadOnlyList<ImpactEntry> entries)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            // A hit record names its entry in a byte (ResolvedHit.Entry).
            if (entries.Count > byte.MaxValue + 1)
                throw new ArgumentException($"A payload has at most {byte.MaxValue + 1} entries.", nameof(entries));
            var items = new ImpactEntry[entries.Count];
            var primary = -1;
            var repairType = -1;
            for (var i = 0; i < items.Length; ++i)
            {
                var entry = entries[i];
                Validate(entry);
                items[i] = entry;
                switch (entry.Kind)
                {
                    case ImpactKind.Damage:
                    case ImpactKind.Siphon:
                    case ImpactKind.Devour:
                    case ImpactKind.ProgressiveDamage:
                        if (primary < 0) primary = entry.DamageType;
                        HasSiphon |= entry.Kind == ImpactKind.Siphon && entry.Factor > 0f;
                        Devour |= entry.Kind == ImpactKind.Devour;
                        HasRamp |= entry.Kind == ImpactKind.ProgressiveDamage && entry.Power > 0f;
                        break;
                    case ImpactKind.Impulse:
                        HasMomentum |= entry.Power != 0f;
                        break;
                    case ImpactKind.Push:
                    case ImpactKind.RadialPush:
                        HasPush |= entry.Power != 0f;
                        break;
                    case ImpactKind.Teleport:
                        Teleport += entry.Power;
                        break;
                    case ImpactKind.Repair:
                        if (repairType < 0) repairType = entry.DamageType;
                        break;
                    case ImpactKind.RestoreLifetime:
                        Restore += entry.Power;
                        LifetimeLoss += entry.Factor;
                        break;
                    case ImpactKind.CaptureDrones:
                        CaptureDrones = true;
                        break;
                    case ImpactKind.DriveDronesCrazy:
                        DriveDronesCrazy = true;
                        break;
                    case ImpactKind.IgnoreShield:
                        IgnoreShield = true;
                        break;
                }
                HasFalloff |= entry.Falloff;
            }

            Entries = items;
            PrimaryDamageType = primary >= 0 ? primary : repairType >= 0 ? repairType : 0;
        }

        public IReadOnlyList<ImpactEntry> Entries { get; }
        public int Count => Entries.Count;

        // The damage type of the first damage entry, else of the first repair: a contact candidate's type, and the type a
        // decoy or a tail segment takes the total in.
        public int PrimaryDamageType { get; }

        public bool IgnoreShield { get; }
        public bool Devour { get; }
        public bool CaptureDrones { get; }
        public bool DriveDronesCrazy { get; }
        public bool ChangesDroneOwner => CaptureDrones || DriveDronesCrazy;
        public bool HasSiphon { get; }
        public bool HasRamp { get; }
        public bool HasMomentum { get; }
        public bool HasPush { get; }
        public bool HasFalloff { get; }

        // The sum of the teleport distances: legacy moves the target once per entry, along the same heading.
        public float Teleport { get; }

        // The sums of every restore: legacy takes each loss at creation and restores each power per contact.
        public float Restore { get; }
        public float LifetimeLoss { get; }

        public bool Contains(ImpactKind kind)
        {
            for (var i = 0; i < Entries.Count; ++i)
                if (Entries[i].Kind == kind) return true;
            return false;
        }

        // The power of every entry of a kind.
        public float Sum(ImpactKind kind)
        {
            var sum = 0f;
            for (var i = 0; i < Entries.Count; ++i)
                if (Entries[i].Kind == kind) sum += Entries[i].Power;
            return sum;
        }

        // Legacy BulletStats with PowerLevel c (ImpactEntry.WithCharge).
        internal ImpactPayload WithCharge(float charge)
        {
            var items = new ImpactEntry[Entries.Count];
            for (var i = 0; i < items.Length; ++i) items[i] = Entries[i].WithCharge(charge);
            return new ImpactPayload(items);
        }

        // One contact's damage of every damage entry, after the falloff, x scale (1 for a hit, the tick over time), and
        // repair's damage on a hostile target. A missile, a tail segment, a repair bot, a satellite or a decoy takes the
        // total; a ship takes each type with its own resistance. The ramp and the momentum add their own.
        internal float ContactDamage(float scale, float falloff, bool hostile)
        {
            var total = EntryDamage(scale, falloff);
            return hostile ? total + RepairDamage(scale) : total;
        }

        internal float EntryDamage(float scale, float falloff)
        {
            var total = 0f;
            for (var i = 0; i < Entries.Count; ++i)
            {
                var entry = Entries[i];
                if (entry.IsDamage) total += entry.Power * (entry.Falloff ? falloff : 1f) * scale;
            }
            return total;
        }

        // Repair's damage on a hostile target.
        internal float RepairDamage(float scale)
        {
            var total = 0f;
            for (var i = 0; i < Entries.Count; ++i)
                if (Entries[i].Kind == ImpactKind.Repair) total += Entries[i].Factor * scale;
            return total;
        }

        // The momentum of every Impulse entry at the attacker's velocity.
        internal Vec2 Momentum(Vec2 velocity)
        {
            var power = 0f;
            for (var i = 0; i < Entries.Count; ++i)
                if (Entries[i].Kind == ImpactKind.Impulse) power += Entries[i].Power;
            return power * velocity;
        }

        // The damage of every Impulse entry: |Power x velocity| x Factor.
        internal float MomentumDamage(Vec2 velocity)
        {
            var total = 0f;
            var speed = velocity.Length;
            for (var i = 0; i < Entries.Count; ++i)
            {
                var entry = Entries[i];
                if (entry.Kind == ImpactKind.Impulse) total += Math.Abs(entry.Power) * speed * entry.Factor;
            }
            return total;
        }

        // The ramp damage of one contact tick, counted from the contact's first tick (0).
        internal float RampTick(long tick)
        {
            var total = 0f;
            for (var i = 0; i < Entries.Count; ++i)
            {
                var entry = Entries[i];
                if (entry.Kind == ImpactKind.ProgressiveDamage) total += RampTick(entry.Power, entry.Factor, tick);
            }
            return total;
        }

        // The ramp damage of the contact ticks [from, to), counted from the contact's first tick (0). Tick k deals
        // ramp x min(1, k x TickDuration / rampTime) x TickDuration; tick 0 deals none (legacy IsNew). The owner adds
        // one tick at a time; the target owner and the correction replay add ranges, so the sum has a closed form.
        internal static double RampDamage(float ramp, float rampTime, long from, long to)
        {
            from = Math.Max(from, 1L);
            if (to <= from || !(ramp > 0f)) return 0.0;
            var full = rampTime / (double)Battle.TickDuration;
            // Ticks below the first full one grow linearly: k / full.
            var firstFull = Math.Max(from, Math.Min(to, (long)Math.Ceiling(full)));
            var growing = 0.0;
            if (firstFull > from) growing = ((double)from + firstFull - 1) * (firstFull - from) / 2.0 / full;
            return ramp * Battle.TickDuration * (growing + (to - firstFull));
        }

        internal static float RampTick(float ramp, float rampTime, long tick) =>
            tick < 1 || !(ramp > 0f) ? 0f :
            rampTime > 0f ? ramp * Math.Min(1f, tick * Battle.TickDuration / rampTime) * Battle.TickDuration :
            ramp * Battle.TickDuration;

        // The scalar effects of the old definition constructors, in the order the core applied them: the first damage
        // (a siphon or devour carries it), the further damage, the Impulse effect, the pushes, then the ImpactEffects.
        internal static ImpactPayload FromScalars(int damageType, float damage, bool damageFalloff,
            IReadOnlyList<DamageAmount> extraDamage, float momentum, float momentumDamageFactor, int momentumDamageType,
            float push, float radialPush, float radialPushWithFalloff, in ImpactEffects effects)
        {
            var entries = new List<ImpactEntry>();
            var kind = effects.Devour ? ImpactKind.Devour : effects.Siphon > 0f ? ImpactKind.Siphon : ImpactKind.Damage;
            entries.Add(new ImpactEntry(kind, damage, damageType, kind == ImpactKind.Siphon ? effects.Siphon : 0f,
                damageFalloff));
            if (extraDamage != null)
                foreach (var item in extraDamage)
                    entries.Add(ImpactEntry.Damage(item.DamageType, item.Amount, item.Falloff));
            if (momentum != 0f)
                entries.Add(new ImpactEntry(ImpactKind.Impulse, momentum, momentumDamageType, momentumDamageFactor));
            if (push != 0f) entries.Add(new ImpactEntry(ImpactKind.Push, push));
            if (radialPush != 0f) entries.Add(new ImpactEntry(ImpactKind.RadialPush, radialPush));
            if (radialPushWithFalloff != 0f)
                entries.Add(new ImpactEntry(ImpactKind.RadialPush, radialPushWithFalloff, falloff: true));
            effects.AddEntries(entries, damageType);
            return new ImpactPayload(entries);
        }

        private static void Validate(in ImpactEntry entry)
        {
            if (entry.Kind > ImpactKind.IgnoreShield)
                throw new ArgumentOutOfRangeException(nameof(entry), $"Unknown impact kind {entry.Kind}.");
            if (float.IsNaN(entry.Power) || float.IsInfinity(entry.Power))
                throw new ArgumentOutOfRangeException(nameof(entry), $"{entry.Kind}: the power must be finite.");
            var signed = entry.Kind == ImpactKind.Push || entry.Kind == ImpactKind.RadialPush ||
                entry.Kind == ImpactKind.Impulse;
            if (!signed && entry.Power < 0f)
                throw new ArgumentOutOfRangeException(nameof(entry), $"{entry.Kind}: the power must not be negative.");
            if (!(entry.Factor >= 0f) || float.IsInfinity(entry.Factor))
                throw new ArgumentOutOfRangeException(nameof(entry), $"{entry.Kind}: the factor must be finite and not negative.");
            if (entry.Falloff && entry.Kind != ImpactKind.Damage && entry.Kind != ImpactKind.RadialPush)
                throw new ArgumentException($"{entry.Kind} has no falloff.", nameof(entry));
            DamageTypeTable.ValidateIndex(entry.DamageType, nameof(entry));
        }
    }
}
