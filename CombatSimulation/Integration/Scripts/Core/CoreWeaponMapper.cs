using System;
using System.Collections.Generic;
using CombatSimulation.Core;
using CombatSimulation.Physics;
using Constructor;
using GameDatabase.DataModel;
using GameDatabase.Enums;
using GameDatabase.Extensions;
using GameDatabase.Model;

namespace Combat.Integration.Core
{
    // Maps one weapon with new-format ammunition to a core cannon or beam. A weapon with any part the core cannot run
    // is inert as a whole; the reason names that part and its kind (InertReason). The mapper covers:
    // - every impact effect in database order, on bullets and beams alike (ImpactPayload); a beam ignores
    //   RestoreLifetime with a warning; recoil;
    // - SpawnBullet and Detonate triggers, with child bullets mapped as cannon bullets. A child the core cannot run
    //   makes the weapon inert with the child's own reason;
    // - HitAllTargets and DamageOverTime impacts, falloff and radial push effects, bullets without a prefab (the legacy
    //   area bullet) and bullets attached to their ship;
    // - MultiShot and MashineGun weapons; the Rocket, StickyMine, AuraEmitter and Parametric controllers; Manageable
    //   weapons;
    // - shot beams (a beam controller on a Common weapon), beam spread and tracking; beam bolts (a beam shape with the
    //   Projectile or Parametric controller);
    // - RequiredCharging weapons, as a charging cannon or a charged beam; the cooldown of the fire rate is the time of
    //   a full charge;
    // - a Continuous weapon with the AuraEmitter controller, as a continuous cannon;
    // - the black hole's GravityField trigger (docs/combat_simulator/core_weapons.md, "Black hole pull").
    public static class CoreWeaponMapper
    {
        // A child bullet the mapper made, with its modifiers (the trigger colour among them): the ship mapper records its
        // view source.
        public delegate void ChildBullet(BulletDefinition bullet, Ammunition ammunition, WeaponStatModifier stats);

        // A SpawnBullet trigger the mapper made, with its database record, for the view's spawn sound. A trigger past
        // its nesting limit has none, as legacy built no action for it.
        public delegate void SpawnTrigger(BulletTriggerDefinition trigger, BulletTrigger_SpawnBullet source);

        public static DeviceDefinition Map(IWeaponData weapon, int barrelIndex, float armorMultiplier, out InertReason inertReason) =>
            Map(weapon, barrelIndex, armorMultiplier, null, null, out inertReason);

        public static DeviceDefinition Map(IWeaponData weapon, int barrelIndex, float armorMultiplier, ChildBullet children,
            SpawnTrigger spawns, out InertReason inertReason)
        {
            var stats = weapon.Weapon.Stats;
            var ammunition = weapon.Ammunition;
            var modifier = weapon.Stats;

            if (!TryCheckTriggers(ammunition, out var hasGameplayTriggers, out inertReason))
                return null;
            if (!TryGetEffects(ammunition, hasGameplayTriggers, out var effects, out inertReason))
                return null;

            var cooldown = Cooldown(stats.FireRate, modifier.FireRateMultiplier.Value);
            if (float.IsInfinity(cooldown))
                return Inert(InertReason.Intended("fire rate blocked by modifiers"), out inertReason);

            var body = ammunition.Body;
            var energyCost = body.EnergyCost * modifier.EnergyCostMultiplier.Value;
            var range = body.Range * modifier.RangeMultiplier.Value;

            var spread = stats.Spread * DegreesToRadians;
            switch (stats.WeaponClass)
            {
                case WeaponClass.Common when ammunition.Controller is BulletController_Beam:
                    if (!TryCheckBeam(ammunition, hasGameplayTriggers, range, out inertReason, shot: true))
                        return null;
                    // Legacy BulletStats.GetBulletLifetime: a beam controller has no speed.
                    if (!(body.Lifetime > 0f))
                        return Inert(InertReason.Data("shot beam without lifetime"), out inertReason);
                    var beamContext = new Context(armorMultiplier, children, spawns);
                    var beamTriggers = MapTriggers(ammunition, modifier, 0, beamContext, out inertReason);
                    if (beamTriggers == null) return null;
                    beamContext.Commit();
                    return BeamDefinition.Shot(barrelIndex, cooldown, energyCost, range, 0f, body.Lifetime,
                        spread: spread, trackingAngle: TrackingAngle(ammunition), friendlyFire: FriendlyFire(body, modifier),
                        triggers: beamTriggers, impact: ammunition.ImpactType == BulletImpactType.HitAllTargets ?
                            BulletImpact.AllTargets : BulletImpact.OverTime, scale: BeamScale(ammunition, modifier),
                        payload: effects.ToPayload(modifier));
                case WeaponClass.Common:
                case WeaponClass.MultiShot:
                case WeaponClass.MashineGun:
                case WeaponClass.Manageable:
                    var mode = ToCannonMode(stats.WeaponClass);
                    var magazine = mode == CannonMode.MultiShot || mode == CannonMode.MachineGun ? stats.Magazine : 1;
                    if (magazine < 1)
                        return Inert(InertReason.Data($"weapon class {stats.WeaponClass} without magazine"), out inertReason);
                    // Fire-rate modifiers scale the shots of a magazine too.
                    var magazineCooldown = mode == CannonMode.MachineGun
                        ? Cooldown(stats.MagazineFireRate, modifier.FireRateMultiplier.Value)
                        : 0f;
                    if (float.IsInfinity(magazineCooldown))
                        return Inert(InertReason.Intended("fire rate blocked by modifiers"), out inertReason);
                    var context = new Context(armorMultiplier, children, spawns);
                    var bullet = MapBullet(ammunition, modifier, effects, 0, context, out inertReason);
                    if (bullet == null)
                        return null;
                    context.Commit();
                    return new CannonDefinition(barrelIndex, cooldown, energyCost, spread, bullet, mode, magazine,
                        magazineCooldown);
                // Legacy ChargeableCannon: a fire rate of 0 or below never charges.
                case WeaponClass.RequiredCharging when !(cooldown > 0f):
                    return Inert(InertReason.Data("charging weapon without fire rate"), out inertReason);
                case WeaponClass.RequiredCharging when ammunition.Controller is BulletController_Beam:
                    if (!TryCheckBeam(ammunition, hasGameplayTriggers, range, out inertReason))
                        return null;
                    if (!(body.Lifetime > 0f))
                        return Inert(InertReason.Data("shot beam without lifetime"), out inertReason);
                    return BeamDefinition.Charged(barrelIndex, cooldown, energyCost, range, 0f, body.Lifetime,
                        spread: spread, trackingAngle: TrackingAngle(ammunition), friendlyFire: FriendlyFire(body, modifier),
                        scale: BeamScale(ammunition, modifier), payload: effects.ToPayload(modifier));
                case WeaponClass.RequiredCharging:
                    var chargeContext = new Context(armorMultiplier, children, spawns);
                    var charged = MapBullet(ammunition, modifier, effects, 0, chargeContext, out inertReason);
                    if (charged == null)
                        return null;
                    chargeContext.Commit();
                    return CannonDefinition.Charged(barrelIndex, cooldown, energyCost, spread, charged);
                // Legacy ContinuousCannon with a non-beam bullet: hold one aura or harpoon and renew its lifetime.
                case WeaponClass.Continuous when ammunition.Controller is BulletController_AuraEmitter ||
                    ammunition.Controller is BulletController_Harpoon:
                    var continuousContext = new Context(armorMultiplier, children, spawns);
                    var continuousBullet = MapBullet(ammunition, modifier, effects, 0, continuousContext, out inertReason);
                    if (continuousBullet == null)
                        return null;
                    continuousContext.Commit();
                    return new CannonDefinition(barrelIndex, cooldown, energyCost, spread, continuousBullet, CannonMode.Continuous);
                case WeaponClass.Continuous:
                    if (ammunition.Controller.Type != BulletControllerType.Beam)
                        return Inert(InertReason.Gap($"continuous weapon with controller {ammunition.Controller.Type}"), out inertReason);
                    if (!TryCheckBeam(ammunition, hasGameplayTriggers, range, out inertReason))
                        return null;

                    return new BeamDefinition(barrelIndex, cooldown, energyCost * body.Lifetime, energyCost, range, 0f,
                        spread: spread, trackingAngle: TrackingAngle(ammunition), friendlyFire: FriendlyFire(body, modifier),
                        scale: BeamScale(ammunition, modifier), payload: effects.ToPayload(modifier));
                default:
                    return Inert(InertReason.Gap($"weapon class {stats.WeaponClass}"), out inertReason);
            }
        }

        // The bullet of a device without a weapon, as legacy BulletFactory builds it from the device's modifier at
        // power level 1. A beam, or a bullet that needs its live ship, cannot be a death spawn.
        public static BulletDefinition MapDeviceBullet(Ammunition ammunition, WeaponStatModifier modifier,
            float armorMultiplier, ChildBullet children, SpawnTrigger spawns, out InertReason inertReason)
        {
            if (!TryCheckTriggers(ammunition, out var hasGameplayTriggers, out inertReason) ||
                !TryGetEffects(ammunition, hasGameplayTriggers, out var effects, out inertReason))
                return null;
            if (ammunition.Controller is BulletController_Beam)
                return InertBullet(InertReason.Gap("device with a beam"), out inertReason);
            if (ammunition.Body.AttachedToParent || ammunition.Controller is BulletController_Harpoon)
                return InertBullet(InertReason.Gap("death spawn attached to its ship"), out inertReason);

            var context = new Context(armorMultiplier, children, spawns);
            var bullet = MapBullet(ammunition, modifier, effects, 0, context, out inertReason);
            if (bullet == null)
                return null;
            context.Commit();
            return bullet;
        }

        // Common shot beams also take Hit spawn triggers and one hit per target.
        private static bool TryCheckBeam(Ammunition ammunition, bool hasGameplayTriggers, float range,
            out InertReason inertReason, bool shot = false)
        {
            if (hasGameplayTriggers && (!shot || !HasOnlyBeamHitSpawns(ammunition)))
                inertReason = InertReason.Gap($"beam with trigger {FirstGameplayTrigger(ammunition)}");
            else if (ammunition.ImpactType != BulletImpactType.DamageOverTime &&
                (!shot || ammunition.ImpactType != BulletImpactType.HitAllTargets))
                inertReason = InertReason.Gap($"beam with impact {ammunition.ImpactType}");
            else if (!(range > 0f))
                inertReason = InertReason.Data("beam without range");
            // Legacy BulletFactory leaves a beam without a parent at its spawn pose; the core ray rides on its barrel.
            else if (!ammunition.Body.AttachedToParent)
                inertReason = InertReason.Gap("beam not attached to the parent");
            else
                inertReason = null;
            return inertReason == null;
        }

        // Legacy BulletStats.BodySize, as a bullet's: the falloff diameter around the beam origin.
        private static float BeamScale(Ammunition ammunition, WeaponStatModifier modifier) =>
            ammunition.Body.Size * (IsArea(ammunition) ? modifier.AoeRadiusMultiplier.Value : 1f);

        private static bool IsArea(Ammunition ammunition) =>
            ammunition.ImpactType != BulletImpactType.HitFirstTarget && ammunition.Effects.Count > 0;

        private static bool HasOnlyBeamHitSpawns(Ammunition ammunition)
        {
            foreach (var trigger in ammunition.Triggers)
                if (trigger is BulletTrigger_Detonate || trigger is BulletTrigger_GravityField ||
                    trigger is BulletTrigger_SpawnBullet && trigger.Condition != BulletTriggerCondition.Hit) return false;
            return true;
        }

        // The database clamps it to [0, 180°].
        // The ammunition's own flag, or Frontier's ForceFriendlyFire (the Berserker captain perk, legacy BulletFactory).
        // A child bullet takes its parent's modifier, so it keeps the flag.
        private static bool FriendlyFire(BulletBody body, WeaponStatModifier modifier) =>
            body.FriendlyFire || modifier.ForceFriendlyFire;

        private static float TrackingAngle(Ammunition ammunition) =>
            Math.Min(((BulletController_Beam)ammunition.Controller).TrackingAngle * DegreesToRadians, (float)Math.PI);

        // Legacy WeaponFactory: MultishotCannon, MachineGun and ManageableCannon; every other class with projectiles is a
        // CommonCannon.
        private static CannonMode ToCannonMode(WeaponClass weaponClass)
        {
            switch (weaponClass)
            {
                case WeaponClass.MultiShot:
                    return CannonMode.MultiShot;
                case WeaponClass.MashineGun:
                    return CannonMode.MachineGun;
                case WeaponClass.Manageable:
                    return CannonMode.Manageable;
                default:
                    return CannonMode.Single;
            }
        }

        // A projectile of a cannon (level 0) or a child bullet (level > 0, legacy BulletStats with isNested). Legacy
        // BulletFactory: damage x DamageMultiplier, push x EffectPowerMultiplier; Impulse power x WeightMultiplier, its
        // Factor x DamageMultiplier; recoil x WeightMultiplier
        // (BulletStats.Recoil), none for a bullet attached to its parent (ApplyRecoil). Power level 1: no charge. A child
        // also scales its speed and range by AoeRadiusMultiplier.
        private static BulletDefinition MapBullet(Ammunition ammunition, WeaponStatModifier modifier, in Effects effects,
            int level, Context context, out InertReason inertReason)
        {
            var body = ammunition.Body;
            var nested = level > 0;

            var harpoon = false;
            var homing = false;
            var magnetic = false;
            var rocket = false;
            var stickyLifetime = 0f;
            var aura = false;
            var startingVelocity = 1f;
            var inertia = 0f;
            IParametricPath parametric = null;
            switch (ammunition.Controller)
            {
                case BulletController_Projectile _:
                    break;
                case BulletController_Homing controller:
                    // SmartAim is not supported: no built-in ammunition sets it.
                    if (controller.SmartAim)
                        return InertBullet(InertReason.Gap("homing with smart aim"), out inertReason);
                    homing = true;
                    magnetic = controller.IgnoreRotation;
                    startingVelocity = controller.StartingVelocityModifier;
                    inertia = controller.Inertia;
                    break;
                case BulletController_Rocket controller:
                    // Legacy RocketController does nothing while the bullet rides on its parent.
                    rocket = !body.AttachedToParent;
                    startingVelocity = controller.StartingVelocityModifier;
                    inertia = controller.Inertia;
                    break;
                case BulletController_Harpoon _:
                    if (body.AttachedToParent || nested || !(body.Range > 0f))
                        return InertBullet(InertReason.Gap("harpoon without a ship parent or range"), out inertReason);
                    harpoon = true;
                    break;
                case BulletController_StickyMine controller:
                    if (body.AttachedToParent)
                        return InertBullet(InertReason.Gap("sticky bullet attached to the parent"), out inertReason);
                    if (!(controller.Lifetime > 0f))
                        return InertBullet(InertReason.Data("sticky bullet without lifetime"), out inertReason);
                    stickyLifetime = controller.Lifetime;
                    break;
                // Legacy AuraController grows over Body.Lifetime; without one it divides by zero.
                case BulletController_AuraEmitter _:
                    if (!(body.Lifetime > 0f))
                        return InertBullet(InertReason.Data("aura without lifetime"), out inertReason);
                    aura = true;
                    break;
                case BulletController_Parametric controller:
                    parametric = new CoreParametricPath(controller);
                    break;
                default:
                    return InertBullet(InertReason.Gap($"cannon with controller {ammunition.Controller.Type}"), out inertReason);
            }
            // Legacy AuraController sizes the aura by its lifetime, which its weapon renews. No built-in aura restores it.
            if (aura && effects.Has(ImpactEffectType.RestoreLifetime))
                return InertBullet(InertReason.Gap("aura with restore lifetime"), out inertReason);
            var impact = ToImpact(ammunition.ImpactType);

            // Without a prefab legacy uses the area-of-effect bullet (BulletFactory.BulletShape: Mine). A beam shape on
            // a cannon is a beam bolt (legacy MovingBeamController). Its body touches nothing, so its circle carries
            // only the pose.
            var shape = body.BulletPrefab != null ? body.BulletPrefab.Shape : BulletShape.Mine;
            var beamBolt = IsBeamShape(shape);
            WaveDefinition wave = null;
            if (shape == BulletShape.Wave)
            {
                var prefab = body.BulletPrefab;
                if (aura || prefab.Margins >= 1f || prefab.Deformation <= -1f)
                    return InertBullet(InertReason.Gap("wave with degenerate shape or aura"), out inertReason);
                // The arc's scale follows its age; a path would scale it too.
                if (parametric != null)
                    return InertBullet(InertReason.Gap("parametric wave"), out inertReason);
                wave = new WaveDefinition(prefab.Margins, prefab.Deformation);
            }
            float colliderRadius;
            if (beamBolt)
            {
                if (!(ammunition.Controller is BulletController_Projectile) && parametric == null)
                    return InertBullet(InertReason.Gap($"beam bolt with controller {ammunition.Controller.Type}"), out inertReason);
                if (body.HitPoints > 0f)
                    return InertBullet(InertReason.Gap("beam bolt with hit points"), out inertReason);
                if (body.AttachedToParent)
                    return InertBullet(InertReason.Gap("beam bolt attached to the parent"), out inertReason);
                colliderRadius = BeamBoltRadius;
            }
            else if (!TryGetColliderRadius(shape, body.BulletPrefab, out colliderRadius))
                return InertBullet(InertReason.Gap($"bullet shape {shape}"), out inertReason);

            // Physics attaches bullets to bodies only; legacy attaches a child to its parent bullet.
            if (body.AttachedToParent && nested)
                return InertBullet(InertReason.Gap("bullet attached to a bullet"), out inertReason);
            if (body.AttachedToParent && homing)
                return InertBullet(InertReason.Gap("homing bullet attached to the parent"), out inertReason);

            // Legacy BulletStats.BodySize: an area with effects also scales by AoeRadiusMultiplier. A positive
            // Body.Lifetime replaces range / speed (GetBulletLifetime). Legacy AuraController grows the body to
            // 2 x BodySize, its full size.
            var aoe = nested ? modifier.AoeRadiusMultiplier.Value : 1f;
            var scale = body.Size * (IsArea(ammunition) ? modifier.AoeRadiusMultiplier.Value : 1f) * (aura ? 2f : 1f);
            var radius = colliderRadius * scale;
            var speed = body.Velocity * modifier.VelocityMultiplier.Value * aoe;
            var range = body.Range * modifier.RangeMultiplier.Value * aoe;
            var lifetime = body.Lifetime > 0f ? body.Lifetime : 0f;
            if (!(radius > 0f) || !(speed >= 0f) || !(range >= 0f) || !(lifetime > 0f || (speed > 0f && range > 0f)))
                return InertBullet(InertReason.Data("bullet without size, speed or range"), out inertReason);
            // Legacy BulletFactory makes a moving beam only with a speed; without one its ray never gets a length. A
            // Parametric beam without a speed takes its ray from its path.
            if (beamBolt && !(speed > 0f) && parametric == null)
                return InertBullet(InertReason.Data("beam bolt without speed"), out inertReason);
            // Legacy BulletFactory.CreateController: Length, or BodySize when it is 0 (BulletStats.Length: a child also
            // scales it by AoeRadiusMultiplier).
            var beamLength = !beamBolt ? 0f : body.Length > 0f ? body.Length * aoe : scale;

            var triggers = MapTriggers(ammunition, modifier, level, context, out inertReason);
            if (triggers == null)
                return null;
            GetPull(ammunition, modifier, out var pullRadius, out var pullAcceleration);

            var bullet = new BulletDefinition(
                radius,
                speed,
                range,
                0f,
                inertia: inertia * modifier.WeightMultiplier.Value,
                parentVelocityEffect: body.ParentVelocityEffect,
                hitPoints: body.HitPoints * context.ArmorMultiplier * modifier.HitPointsMultiplier.Value,
                homing: homing,
                startingVelocityMultiplier: startingVelocity,
                recoil: body.AttachedToParent || nested ? 0f : body.Recoil * modifier.WeightMultiplier.Value,
                triggers: triggers,
                detonateWhenDestroyed: body.DetonateWhenDestroyed,
                canBeDisarmed: body.CanBeDisarmed,
                impact: impact,
                lifetime: lifetime,
                scale: scale,
                attachedToParent: body.AttachedToParent,
                rocket: rocket,
                stickyLifetime: stickyLifetime,
                magnetic: magnetic,
                hasDirection: shape.HasDirection(),
                beamLength: beamLength,
                piercing: shape == BulletShape.PiercingLaser,
                aura: aura,
                friendlyFire: FriendlyFire(body, modifier),
                circleCenter: shape == BulletShape.CircularSaw ? new Vec2(0.4f * scale, 0f) : Vec2.Zero, wave: wave, harpoon: harpoon,
                addSizeToAimRange: body.AiBulletBehavior != AiBulletBehavior.Beam && body.AiBulletBehavior != AiBulletBehavior.AreaOfEffect,
                pullRadius: pullRadius, pullAcceleration: pullAcceleration,
                path: parametric, payload: effects.ToPayload(modifier));

            inertReason = null;
            return bullet;
        }

        // Black hole rule 3: the radius is Size x AoeRadiusMultiplier, as legacy; the acceleration is PowerMultiplier
        // without the multiplier (legacy quirk dropped). TryCheckTriggers allows one field, on Created.
        private static void GetPull(Ammunition ammunition, WeaponStatModifier modifier, out float radius,
            out float acceleration)
        {
            radius = 0f;
            acceleration = 0f;
            foreach (var trigger in ammunition.Triggers)
            {
                if (!(trigger is BulletTrigger_GravityField field) || field.Condition != BulletTriggerCondition.Created)
                    continue;
                radius = field.Size * modifier.AoeRadiusMultiplier.Value;
                acceleration = field.PowerMultiplier;
            }
        }

        // Legacy BulletFactory.BulletTriggerBuilder.Build: triggers in order, then the OutOfAmmo triggers with the
        // conditions of the spawn triggers that reached the nesting limit. A Detonate trigger acts only on Hit or Expired;
        // on any other condition legacy ignores its result. Differs from legacy on purpose
        // (docs/combat_simulator/behaviour_changes.md, "OutOfAmmo detonation"): legacy builds an OutOfAmmo Detonate
        // with the OutOfAmmo condition itself, so it does nothing; the core gives it the conditions too.
        private static List<BulletTriggerDefinition> MapTriggers(Ammunition ammunition, WeaponStatModifier modifier,
            int level, Context context, out InertReason inertReason)
        {
            var result = new List<BulletTriggerDefinition>();
            var outOfAmmo = BulletTriggerConditions.None;
            var hasOutOfAmmo = false;
            foreach (var trigger in ammunition.Triggers)
            {
                if (trigger.Condition == BulletTriggerCondition.Undefined)
                    continue;
                if (trigger.Condition == BulletTriggerCondition.OutOfAmmo)
                {
                    hasOutOfAmmo = true;
                    continue;
                }

                var condition = ToCondition(trigger.Condition);
                switch (trigger)
                {
                    case BulletTrigger_SpawnBullet spawn:
                        if (spawn.Ammunition == null)
                            continue;
                        var limit = spawn.MaxNestingLevel > 0 ? spawn.MaxNestingLevel : MaxNestingLevel;
                        if (level >= limit)
                        {
                            outOfAmmo |= condition;
                            continue;
                        }
                        var child = MapSpawn(spawn, condition, ammunition, modifier, level, context, out inertReason);
                        if (child == null)
                            return null;
                        result.Add(child);
                        context.Add(child, spawn);
                        break;
                    case BulletTrigger_Detonate _:
                        if ((condition & (BulletTriggerConditions.Hit | BulletTriggerConditions.Expired)) != 0)
                            result.Add(BulletTriggerDefinition.Detonate(condition));
                        break;
                }
            }

            if (hasOutOfAmmo && outOfAmmo != BulletTriggerConditions.None)
            {
                foreach (var trigger in ammunition.Triggers)
                {
                    if (trigger.Condition != BulletTriggerCondition.OutOfAmmo)
                        continue;
                    if (trigger is BulletTrigger_Detonate)
                    {
                        if ((outOfAmmo & (BulletTriggerConditions.Hit | BulletTriggerConditions.Expired)) != 0)
                            result.Add(BulletTriggerDefinition.Detonate(outOfAmmo));
                        continue;
                    }
                    if (!(trigger is BulletTrigger_SpawnBullet spawn) || spawn.Ammunition == null)
                        continue;
                    // Legacy builds it without a nesting check.
                    var child = MapSpawn(spawn, outOfAmmo, ammunition, modifier, level, context, out inertReason);
                    if (child == null)
                        return null;
                    result.Add(child);
                    context.Add(child, spawn);
                }
            }

            inertReason = null;
            return result;
        }

        // Legacy BulletTriggerBuilder.CreateFactory: the child's modifiers, colour and random factor.
        private static BulletTriggerDefinition MapSpawn(BulletTrigger_SpawnBullet trigger, BulletTriggerConditions condition,
            Ammunition parent, WeaponStatModifier modifier, int level, Context context, out InertReason inertReason)
        {
            var ammunition = trigger.Ammunition;
            if (!TryCheckTriggers(ammunition, out var hasGameplayTriggers, out inertReason) ||
                !TryGetEffects(ammunition, hasGameplayTriggers, out var effects, out inertReason))
                return null;

            if (!(parent.Controller is BulletController_Beam) && trigger.Cooldown > 0f &&
                condition == BulletTriggerConditions.Hit && parent.Body.HitPoints > 0f)
            {
                inertReason = InertReason.Gap("SpawnBullet on Hit with cooldown");
                return null;
            }
            var stats = modifier;
            var parentColor = modifier.Color ?? parent.Body.Color;
            stats.Color = trigger.ColorMode.Apply(trigger.Color.ToUnity(), parentColor.ToUnity()).ToData();
            if (trigger.PowerMultiplier > 0f)
            {
                stats.DamageMultiplier *= trigger.PowerMultiplier;
                stats.EffectPowerMultiplier *= trigger.PowerMultiplier;
            }
            if (trigger.Size > 0f)
            {
                stats.AoeRadiusMultiplier *= trigger.Size;
                stats.WeightMultiplier *= trigger.Size;
                stats.RangeMultiplier *= trigger.Size;
            }

            if (!TrySample(trigger, out var pattern, out inertReason))
                return null;

            // Legacy builds children lazily, per spawned bullet; the mapper builds each child once.
            var key = (ammunition, level + 1, stats);
            if (!context.Bullets.TryGetValue(key, out var bullet))
            {
                if (context.Bullets.Count >= MaxChildBullets)
                {
                    inertReason = InertReason.Intended("too many child bullets");
                    return null;
                }
                bullet = MapBullet(ammunition, stats, effects, level + 1, context, out inertReason);
                if (bullet == null)
                    return null;
                context.Bullets.Add(key, bullet);
                context.Add(bullet, ammunition, stats);
            }

            inertReason = null;
            return BulletTriggerDefinition.Spawn(condition, bullet, pattern, trigger.RandomFactor,
                condition == BulletTriggerConditions.Hit && parent.Controller is BulletController_Beam ? trigger.Cooldown : 0f);
        }

        // Legacy SpawnBulletsAction: Quantity children (at least one); child i turns by Rotation(i) degrees and starts at
        // (OffsetX(i), OffsetY(i)). A RANDOM call becomes a span: the expression is sampled with the call returning its
        // minimum, its maximum and the midpoint. More than one call, RANDOM_INT, or a result that is not linear in the
        // draw cannot be expressed.
        private static bool TrySample(BulletTrigger_SpawnBullet trigger, out BulletSpawnPattern pattern, out InertReason inertReason)
        {
            var count = Math.Max(trigger.Quantity, 1);
            var slots = new SpawnSlot[count];
            for (var i = 0; i < count; ++i)
            {
                var index = i;
                if (!TrySample(() => trigger.Rotation(index), out var rotation, out var rotationSpan) ||
                    !TrySample(() => trigger.OffsetX(index), out var x, out var xSpan) ||
                    !TrySample(() => trigger.OffsetY(index), out var y, out var ySpan))
                {
                    pattern = null;
                    inertReason = InertReason.Gap("spawn expression with RANDOM");
                    return false;
                }
                slots[i] = new SpawnSlot(rotation * DegreesToRadians, rotationSpan * DegreesToRadians, new Vec2(x, y),
                    new Vec2(xSpan, ySpan));
            }

            pattern = new BulletSpawnPattern(slots);
            inertReason = null;
            return true;
        }

        private static bool TrySample(Func<float> expression, out float value, out float span)
        {
            value = RandomStateSource.Probe(expression, 0f, out var calls, out var intCalls);
            span = 0f;
            if (intCalls > 0 || calls > 1)
                return false;
            if (calls == 0)
                return true;

            var high = RandomStateSource.Probe(expression, 1f, out _, out _);
            var middle = RandomStateSource.Probe(expression, 0.5f, out _, out _);
            span = high - value;
            return Math.Abs(middle - (value + 0.5f * span)) <= LinearTolerance * Math.Max(1f, Math.Abs(span));
        }

        private static BulletTriggerConditions ToCondition(BulletTriggerCondition condition)
        {
            switch (condition)
            {
                case BulletTriggerCondition.Created: return BulletTriggerConditions.Created;
                case BulletTriggerCondition.Destroyed: return BulletTriggerConditions.Destroyed;
                case BulletTriggerCondition.Hit: return BulletTriggerConditions.Hit;
                case BulletTriggerCondition.Disarmed: return BulletTriggerConditions.Disarmed;
                case BulletTriggerCondition.Expired: return BulletTriggerConditions.Expired;
                case BulletTriggerCondition.Detonated: return BulletTriggerConditions.Detonated;
                default: return BulletTriggerConditions.None;
            }
        }

        // Sound and static visual triggers are ignored. SpawnBullet and Detonate run in the core, except on the
        // Cooldown condition. GravityField is the pull field: one, on Created only, as the built-in black hole; legacy
        // creates the field on other conditions too.
        private static bool TryCheckTriggers(Ammunition ammunition, out bool hasGameplayTriggers, out InertReason inertReason)
        {
            hasGameplayTriggers = false;
            var fields = 0;
            foreach (var trigger in ammunition.Triggers)
            {
                switch (trigger.EffectType)
                {
                    case BulletEffectType.None:
                    case BulletEffectType.PlaySfx:
                    case BulletEffectType.SpawnStaticSfx:
                        continue;
                    case BulletEffectType.SpawnBullet:
                        if (trigger.Condition == BulletTriggerCondition.Cooldown)
                        {
                            inertReason = InertReason.Gap("SpawnBullet on Cooldown");
                            return false;
                        }
                        hasGameplayTriggers = true;
                        continue;
                    case BulletEffectType.Detonate:
                        hasGameplayTriggers = true;
                        continue;
                    case BulletEffectType.GravityField:
                        if (trigger.Condition == BulletTriggerCondition.Undefined)
                            continue;
                        if (trigger.Condition != BulletTriggerCondition.Created || ++fields > 1)
                        {
                            inertReason = InertReason.Gap(fields > 1 ? "several gravity fields" : $"GravityField on {trigger.Condition}");
                            return false;
                        }
                        hasGameplayTriggers = true;
                        continue;
                    default:
                        inertReason = InertReason.Gap($"trigger {trigger.EffectType}");
                        return false;
                }
            }

            inertReason = null;
            return true;
        }

        private static BulletEffectType FirstGameplayTrigger(Ammunition ammunition)
        {
            foreach (var trigger in ammunition.Triggers)
                if (trigger.EffectType == BulletEffectType.SpawnBullet || trigger.EffectType == BulletEffectType.Detonate ||
                    trigger.EffectType == BulletEffectType.GravityField && trigger.Condition != BulletTriggerCondition.Undefined)
                    return trigger.EffectType;
            return BulletEffectType.None;
        }

        // The ammunition's effects in database order with their raw powers; ToPayload applies a modifier. Legacy
        // BulletFactory: damage, drain shield, repair and recharge shield x DamageMultiplier; push, pull, drain energy,
        // slow-down and roll x EffectPowerMultiplier; recharge energy x EffectPowerMultiplier x EnergyCostMultiplier;
        // the Impulse effect's power x WeightMultiplier and its Factor x DamageMultiplier; teleport and restore raw. A
        // repair or recharge Factor of 0 means 1: the hostile branch takes Power x Factor.
        private readonly struct Effects
        {
            public Effects(List<ImpactEffect> items) => Items = items;

            public readonly List<ImpactEffect> Items;

            public bool Has(ImpactEffectType type)
            {
                foreach (var item in Items)
                    if (item.Type == type) return true;
                return false;
            }

            public ImpactPayload ToPayload(WeaponStatModifier modifier)
            {
                var damage = modifier.DamageMultiplier.Value;
                var power = modifier.EffectPowerMultiplier.Value;
                var energy = power * modifier.EnergyCostMultiplier.Value;
                var entries = new List<ImpactEntry>(Items.Count);
                foreach (var item in Items)
                {
                    var type = (int)item.DamageType;
                    var factor = Math.Max(0f, item.Factor);
                    var hostile = item.Factor > 0f ? item.Factor : 1f;
                    switch (item.Type)
                    {
                        case ImpactEffectType.Damage:
                            entries.Add(ImpactEntry.Damage(type, item.Power * damage));
                            break;
                        case ImpactEffectType.DamageWithFalloff:
                            entries.Add(ImpactEntry.Damage(type, item.Power * damage, true));
                            break;
                        case ImpactEffectType.SiphonHitPoints:
                            entries.Add(new ImpactEntry(ImpactKind.Siphon, item.Power * damage, type, factor));
                            break;
                        case ImpactEffectType.Devour:
                            entries.Add(new ImpactEntry(ImpactKind.Devour, item.Power * damage, type));
                            break;
                        case ImpactEffectType.ProgressiveDamage:
                            entries.Add(new ImpactEntry(ImpactKind.ProgressiveDamage, item.Power * damage, type, factor));
                            break;
                        case ImpactEffectType.Impulse:
                            entries.Add(new ImpactEntry(ImpactKind.Impulse, item.Power * modifier.WeightMultiplier.Value, type,
                                factor * damage));
                            break;
                        case ImpactEffectType.Push:
                            entries.Add(new ImpactEntry(ImpactKind.Push, item.Power * power));
                            break;
                        case ImpactEffectType.Pull:
                            entries.Add(new ImpactEntry(ImpactKind.Push, -item.Power * power));
                            break;
                        case ImpactEffectType.PushFromCenter:
                            entries.Add(new ImpactEntry(ImpactKind.RadialPush, item.Power * power));
                            break;
                        case ImpactEffectType.PullToCenter:
                            entries.Add(new ImpactEntry(ImpactKind.RadialPush, -item.Power * power));
                            break;
                        case ImpactEffectType.PushFromCenterWithFalloff:
                            entries.Add(new ImpactEntry(ImpactKind.RadialPush, item.Power * power, falloff: true));
                            break;
                        case ImpactEffectType.DrainEnergy:
                            entries.Add(new ImpactEntry(ImpactKind.EnergyDrain, item.Power * power));
                            break;
                        case ImpactEffectType.DrainShield:
                            entries.Add(new ImpactEntry(ImpactKind.ShieldDrain, item.Power * damage));
                            break;
                        case ImpactEffectType.SlowDown:
                            entries.Add(new ImpactEntry(ImpactKind.SlowDown, item.Power * power));
                            break;
                        case ImpactEffectType.Roll:
                            entries.Add(new ImpactEntry(ImpactKind.Roll, item.Power * power));
                            break;
                        case ImpactEffectType.Teleport:
                            entries.Add(new ImpactEntry(ImpactKind.Teleport, item.Power));
                            break;
                        case ImpactEffectType.Repair:
                            entries.Add(new ImpactEntry(ImpactKind.Repair, item.Power * damage, type, item.Power * hostile * damage));
                            break;
                        case ImpactEffectType.RechargeEnergy:
                            entries.Add(new ImpactEntry(ImpactKind.RechargeEnergy, item.Power * energy, 0,
                                item.Power * hostile * energy));
                            break;
                        case ImpactEffectType.RechargeShield:
                            entries.Add(new ImpactEntry(ImpactKind.RechargeShield, item.Power * damage, 0,
                                item.Power * hostile * damage));
                            break;
                        case ImpactEffectType.RestoreLifetime:
                            entries.Add(new ImpactEntry(ImpactKind.RestoreLifetime, item.Power, 0, factor));
                            break;
                        case ImpactEffectType.CaptureDrones:
                            entries.Add(new ImpactEntry(ImpactKind.CaptureDrones, 0f));
                            break;
                        case ImpactEffectType.DriveDronesCrazy:
                            entries.Add(new ImpactEntry(ImpactKind.DriveDronesCrazy, 0f));
                            break;
                        case ImpactEffectType.IgnoreShield:
                            entries.Add(new ImpactEntry(ImpactKind.IgnoreShield, 0f));
                            break;
                    }
                }
                return new ImpactPayload(entries);
            }
        }

        // The effects the core runs, in database order. Legacy ProgressiveDamageAction acts over time only, so other
        // impacts drop it, as an entry without power. Legacy BulletFactory drops the Impulse effect over time with a
        // warning (AddImpulseAction); the core also drops RestoreLifetime on a beam with a warning. The weapon keeps
        // its other effects. At least one effect besides IgnoreShield, unless there is a gameplay trigger.
        private static bool TryGetEffects(Ammunition ammunition, bool hasGameplayTriggers, out Effects effects,
            out InertReason inertReason)
        {
            effects = default;
            var items = new List<ImpactEffect>(ammunition.Effects.Count);
            var acting = false;
            foreach (var effect in ammunition.Effects)
            {
                switch (effect.Type)
                {
                    case ImpactEffectType.Push:
                    case ImpactEffectType.Pull:
                    case ImpactEffectType.PushFromCenter:
                    case ImpactEffectType.PullToCenter:
                    case ImpactEffectType.PushFromCenterWithFalloff:
                        break;
                    case ImpactEffectType.Impulse:
                        if (ammunition.ImpactType != BulletImpactType.DamageOverTime) break;
                        WarnIgnored(ammunition, effect.Type, "Impulse with DamageOverTime is not supported");
                        continue;
                    case ImpactEffectType.ProgressiveDamage:
                        if (ammunition.ImpactType != BulletImpactType.DamageOverTime || !(effect.Power > 0f)) continue;
                        break;
                    // Only the owner could tell when a beam that restores its lifetime expires.
                    case ImpactEffectType.RestoreLifetime when ammunition.Controller is BulletController_Beam:
                        WarnIgnored(ammunition, effect.Type, "RestoreLifetime on a beam is not supported");
                        continue;
                    // Legacy Lifetime.Restore gives back the full lifetime at power 0.
                    case ImpactEffectType.RestoreLifetime when !(effect.Power > 0f):
                        inertReason = InertReason.Data("restore lifetime without power");
                        return false;
                    case ImpactEffectType.Damage:
                    case ImpactEffectType.DamageWithFalloff:
                    case ImpactEffectType.SiphonHitPoints:
                    case ImpactEffectType.Devour:
                    case ImpactEffectType.DrainEnergy:
                    case ImpactEffectType.DrainShield:
                    case ImpactEffectType.SlowDown:
                    case ImpactEffectType.Roll:
                    case ImpactEffectType.Teleport:
                    case ImpactEffectType.Repair:
                    case ImpactEffectType.RechargeEnergy:
                    case ImpactEffectType.RechargeShield:
                    case ImpactEffectType.RestoreLifetime:
                    case ImpactEffectType.CaptureDrones:
                    case ImpactEffectType.DriveDronesCrazy:
                    case ImpactEffectType.IgnoreShield:
                        if (effect.Power < 0f)
                        {
                            inertReason = InertReason.Data($"{effect.Type} with negative power");
                            return false;
                        }
                        break;
                    default:
                        inertReason = InertReason.Gap($"effect {effect.Type}");
                        return false;
                }
                items.Add(effect);
                acting |= effect.Type != ImpactEffectType.IgnoreShield;
            }

            if (items.Count > byte.MaxValue + 1)
            {
                inertReason = InertReason.Data("too many impact effects");
                return false;
            }
            if (!acting && !hasGameplayTriggers)
            {
                inertReason = InertReason.Data("no damage effect");
                return false;
            }

            effects = new Effects(items);
            inertReason = null;
            return true;
        }

        // One warning per ammunition, effect type and session, as legacy BulletFactory.
        private static void WarnIgnored(Ammunition ammunition, ImpactEffectType type, string reason)
        {
            if (IgnoredEffectWarnings.Add((ammunition.Id.Value, type)))
                UnityEngine.Debug.LogWarning($"CoreWeaponMapper: ammunition {ammunition.Id.Value}: {reason}, effect ignored");
        }

        private static readonly HashSet<(int, ImpactEffectType)> IgnoredEffectWarnings =
            new HashSet<(int, ImpactEffectType)>();

        private static BulletImpact ToImpact(BulletImpactType impact)
        {
            switch (impact)
            {
                case BulletImpactType.HitAllTargets: return BulletImpact.AllTargets;
                case BulletImpactType.DamageOverTime: return BulletImpact.OverTime;
                default: return BulletImpact.FirstTarget;
            }
        }

        // Legacy WeaponFactory: a base rate of 0 means no cooldown; a positive rate driven to 0 or below is blocked.
        private static float Cooldown(float fireRate, float multiplier)
        {
            if (fireRate > 0f && multiplier <= 0f) return float.PositiveInfinity;
            var rate = fireRate * multiplier;
            return rate > 0f ? 1f / rate : 0f;
        }

        // The circle collider of the legacy bullet prefab at body size 1 (PrefabCache.GetBulletPrefab).
        private static bool TryGetColliderRadius(BulletShape shape, BulletPrefab prefab, out float radius)
        {
            switch (shape)
            {
                case BulletShape.Wave:
                    radius = 1f; // Actual contacts use WaveDefinition.Shape, scaled by body size and age.
                    return true;
                case BulletShape.Projectile:
                case BulletShape.Rocket:
                case BulletShape.Spark:
                    radius = 0.25f;
                    return true;
                case BulletShape.Mine:
                case BulletShape.CircularSaw:
                case BulletShape.Harpoon:
                    radius = 0.5f;
                    return true;
                // The prefab record's Margins, or the legacy WormHole circle.
                case BulletShape.BlackHole:
                    radius = BlackHoleRadius(prefab);
                    return true;
                default:
                    radius = 0f;
                    return false;
            }
        }

        private const float BeamBoltRadius = 0.25f;

        // The collider and horizon radius (docs/combat_simulator/core_weapons.md, "Black hole pull") of a black hole at
        // body size 1. A record without Margins (0) keeps the legacy WormHole circle, 0.2. The view draws the horizon
        // at the same radius.
        internal static float BlackHoleRadius(BulletPrefab prefab) =>
            prefab != null && prefab.Margins > 0f ? prefab.Margins : LegacyBlackHoleRadius;

        private const float LegacyBlackHoleRadius = 0.2f;

        private static bool IsBeamShape(BulletShape shape) =>
            shape == BulletShape.LaserBeam || shape == BulletShape.LightningBolt ||
            shape == BulletShape.EnergyBeam || shape == BulletShape.PiercingLaser;

        private static DeviceDefinition Inert(InertReason reason, out InertReason inertReason)
        {
            inertReason = reason;
            return null;
        }

        private static BulletDefinition InertBullet(InertReason reason, out InertReason inertReason)
        {
            inertReason = reason;
            return null;
        }

        // The weapon's mapping state. Child sources reach the ship mapper only when the whole weapon maps.
        private sealed class Context
        {
            public Context(float armorMultiplier, ChildBullet children, SpawnTrigger spawns)
            {
                ArmorMultiplier = armorMultiplier;
                _children = children;
                _spawns = spawns;
            }

            public float ArmorMultiplier { get; }

            // Child bullets by ammunition, nesting level and modifiers.
            public readonly Dictionary<(Ammunition, int, WeaponStatModifier), BulletDefinition> Bullets =
                new Dictionary<(Ammunition, int, WeaponStatModifier), BulletDefinition>();

            public void Add(BulletDefinition bullet, Ammunition ammunition, WeaponStatModifier stats)
            {
                if (_children != null) _pending.Add((bullet, ammunition, stats));
            }

            public void Add(BulletTriggerDefinition trigger, BulletTrigger_SpawnBullet source)
            {
                if (_spawns != null) _pendingSpawns.Add((trigger, source));
            }

            public void Commit()
            {
                foreach (var (bullet, ammunition, stats) in _pending)
                    _children(bullet, ammunition, stats);
                foreach (var (trigger, source) in _pendingSpawns)
                    _spawns(trigger, source);
            }

            private readonly ChildBullet _children;
            private readonly SpawnTrigger _spawns;
            private readonly List<(BulletDefinition, Ammunition, WeaponStatModifier)> _pending =
                new List<(BulletDefinition, Ammunition, WeaponStatModifier)>();
            private readonly List<(BulletTriggerDefinition, BulletTrigger_SpawnBullet)> _pendingSpawns =
                new List<(BulletTriggerDefinition, BulletTrigger_SpawnBullet)>();
        }

        // Legacy BulletFactory.MaxNestingLevel.
        private const int MaxNestingLevel = 100;

        // Distinct child bullets of one weapon. Triggers that change the modifiers differently can branch at every level.
        private const int MaxChildBullets = 1000;

        private const float LinearTolerance = 1e-4f;
        private const float DegreesToRadians = (float)(Math.PI / 180.0);
    }
}
