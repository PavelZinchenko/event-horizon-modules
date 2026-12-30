# Core weapons and bullets

Part of [Combat simulator](index.md).

## Bullets and cannon

Devices are explicit code per device (`ShipDevice`), composed from the parts of [Device statuses](core_devices.md#device-statuses).

1. **Definitions.** `ShipDefinition.Devices` lists at most 64 `DeviceDefinition`s; the list index is the device index and its control bit. `ShipDefinition.Barrels` lists `BarrelDefinition`s: the muzzle point and angle in the ship frame (the legacy platform offset included). `CannonDefinition` holds barrel index, cooldown (`1 / FireRate`), energy cost, spread (full angle, radians) and a `BulletDefinition` (radius, speed, range, inertia, `ParentVelocityEffect`, hit points, homing, `StartingVelocityMultiplier`, recoil, and the effects of a contact: an `ImpactPayload`, [Impact payload](#impact-payload)). Deployment creates or resets cached devices for the definition. A missile launcher is a cannon with homing ammunition: legacy launchers are ordinary weapons, and the ammunition decides the behaviour.
2. **Whole ticks.** `TickTime` converts legacy seconds once, at setup, with exact arithmetic. A legacy `>=` check takes ceil(seconds × 50) ticks; a legacy `>` check takes floor(seconds × 50) + 1. A value within 0.001 tick of a boundary counts as on it. Legacy accumulates float time per step, so at an exact multiple it can differ by one tick.
3. **Cannon (legacy `CommonCannon` on a `FixedPlatform`).** At stage 2, after the resources recharge, each device of a ship that is not retreating runs in index order (legacy `ShipRetreatEffect` blocks every system). A cannon fires when its bit is held, its cooldown is over (`CooldownTicks`, a `>=` check; it starts ready), its barrel is ready, and `Energy.TryConsume(cost)` succeeds. A failed check spends nothing.
4. **Barrels.** Weapons on one barrel share a 0.04 s cooldown (legacy weapon platform, a `>` check): 3 ticks. A deployment counts as a barrel shot in the tick before, so the first shot comes 2 ticks after the deploy tick, as in legacy.
5. **Spawn (stage 5).** A device writes a `SpawnRequest` at stage 2; stage 5 creates the bullet. The ID is `CreateChild(ship, tick, device index, barrel index, sequence)`. The angle is the ship angle + the barrel angle + (r − 0.5) × spread, with r from `CounterRandom` (`WeaponSpread`, the bullet ID). The velocity is speed × `StartingVelocityMultiplier` along the angle + the ship velocity × `ParentVelocityEffect`; the ship velocity is the one after stage 4.
6. **Recoil.** An impulse of −`Recoil` × the bullet velocity relative to the ship (legacy `BulletFactory.ApplyRecoil`), at the muzzle point; an off-centre barrel also spins the ship. `Recoil` comes from `Body.Recoil` only, never from the inertia; the mapper sets it to 0 for a bullet attached to its parent. `PreStepVelocity` keeps the stage 4 value.
7. **Store.** `BulletStore` is a struct array with a LIFO free list and generations. The free list grows with the array, so a tick that frees many bullets late in a battle allocates nothing; `EntityRegistry` maps bullet IDs too. A physics bullet maps back to its entry by physics index and `BulletId`. Physics bullets are pass-through, so physics reports every target; the core keeps the first valid hit (contact ordering). The bullet's `Owner` body is its ship, so it never hits that ship.
8. **Filters.** `CollisionFilters` gives one category bit per allegiance group and class, following the legacy layer matrix (four groups; Player and Ally share one). Ship hulls are `Ship(allegiance)` and ignore nothing. An energy bolt is `Energy(allegiance)` and ignores friendly ships and drones and all energy bolts. It hits hostile ships, drones and missiles. A missile is `Missile(allegiance)` and ignores friendly ships, drones, bolts and missiles. It meets hostile ships, drones, missiles and bolts. A test checks every pair against the legacy matrix.
9. **Hits.** At stage 8 each physics hit on a live ship becomes a candidate at its sweep fraction (`BulletSweep`). A cannon bullet stops at its first valid hit, so stage 9 marks it for removal with reason `Death`. The damage then follows the ship pipeline: shield first, then armor. A ship takes the damage of each type with its own resistance; a missile and the hit event take the total. A remote ship gets one hit record per damage type and falloff ([Impact payload](#impact-payload)). A hit on a bullet becomes a candidate only when the target is a missile, with the missile's hit points as `TargetHitPoints` (see Missiles and target grid).
10. **Lifetime.** Range / speed, with a `>` check: `LifetimeTicks`. A bullet spawned at tick s flies in the physics of ticks s to s + `LifetimeTicks` − 1. Stage 11 of the last tick marks it `Expiry`.
11. **Removal (stage 12).** Bullets leave after the ship changes, in entity ID order, so the events do not depend on storage. A bullet outlives the ship that fired it; physics ignores its stale owner body.
12. **Push.** A hit on a ship or drone adds `Push` × the bullet velocity as an impulse at the target's origin (legacy `PushAction`: no spin; negative pulls). Missiles are never pushed: legacy `MissileDamageHandler` drops impulses. On a remote target the attacker's copy moves at once as a prediction; the first hit record carries the impulse, and the target owner applies it when the record arrives.
13. **Impulse** (`ImpactEffectType.Impulse`, legacy `StrikeAction`). An `Impulse` entry: its power is `Power` × `WeightMultiplier`; the charge scales it by (0.5 + 0.5c), as the weight it replaces. Stage 8 sets the candidate's `Momentum` p = power × the bullet velocity at the hit, and adds |p| × the entry's factor (`Factor` × `DamageMultiplier`; 0: push only) of its damage type to the candidate damage. Every target takes that damage, a missile and a shield too. A ship, a drone, a decoy or an asteroid takes p at the contact point: p at its origin, plus the angular impulse cross(point − origin, p), so an off-centre hit spins it. A tail segment takes p at its origin, a repair bot or a satellite at its centre. Shields and missiles take no push. `FirstTarget` applies it once, `AllTargets` once per new contact. `OverTime` rejects it; the mapper drops the effect with one warning per ammunition and keeps the other effects. On a remote ship or decoy the first hit record carries p in its impulse and the spin in `AngularImpulse`; the momentum damage joins the record of its damage type. Several Impulse entries add their momenta, and each deals its own damage. A shot beam with `HitAllTargets` takes it from its carrier's velocity (legacy `WorldVelocity`).

## Missiles and target grid

The rules port legacy `HomingController` on new ammunition, with `W = 1 / (0.2 + 2 × inertia)` (controller `Inertia`; legacy `Body.Weight`).

1. **Missile.** A bullet with hit points above 0 is a missile (legacy `UnitClass.Missile`). It stops at its first valid hit on a ship or a missile (legacy `DetonateAtTargetAction`): impact damage only. Area explosions come from triggers ([Bullet triggers](#bullet-triggers)).
2. **Bullet contacts.** A bolt that hits a missile deals its damage and stops. Two missiles that meet both detonate, whatever their hit points: the candidate of each one stops it. A missile that meets a bolt deals nothing and does not stop (legacy `BulletDamageHandler`); only the hit of the bolt counts.
3. **Lifetime.** Range / speed, as for every bullet (the legacy 1.2 factor is not kept).
4. **Target grid.** At the start of stage 4, `TargetGrid` takes every active ship: entity ID, allegiance, position, hull radius, target priority and missile camouflage chance, at the poses at the start of the step. It is a uniform torus grid with 32 u cells, rebuilt once per tick. It allocates nothing once its arrays fit the battle. Drones join it on the tick after launch: stage 4 precedes the stage 5 spawn.
5. **Target rule.** Range is the centre distance at the nearest torus image minus both radii. The search covers 1.3 × the range of the missile. An enemy with priority `None` (stealth) is never a target. Inside it, the enemy within 30° of the heading with the highest priority wins, then the nearest one. Without one, the enemy with the smallest deviation wins, whatever its priority (legacy). Equal keys go to the lower `EntityId`, so the result does not depend on grid order. Beyond the radius there is no target ([behaviour changes](behaviour_changes.md)). Legacy chases an enemy at any distance, and its choice depends on list order. Missile camouflage (`ShipDefinition.ChanceToAvoidMissile`): each search skips the candidate with that chance. The roll is counter-based (match seed, bullet, tick, candidate; purpose `MissileDodge`), so both cores agree; legacy rolls an unseeded `System.Random`. A drone has priority `Low`, so a missile prefers a ship in its cone; a jammer gives `High`, and so does a decoy ([Decoys](core_devices.md#decoys)), which therefore wins inside the cone.
6. **Search timing.** Legacy runs no search at creation, so the first search is in the tick after the launch. The next one comes 101 ticks later (`TickTime.After(2 s)`). A removed target starts a search at once, at stage 4 of the next tick ([behaviour changes](behaviour_changes.md)). Every search restarts the period.
7. **Steering (stage 4, `HomingSteering`).** Below full speed along the heading, the velocity changes by `normalize(speed × heading − v) × 0.5 × speed × W × dt`. This also removes sideways velocity. The turn rate is `120 × W` deg/s toward the target, and 0 inside ±5° or without a target. The rate is set, not accelerated. Physics never turns a bullet, so the core sets the heading after the turn before the physics step. The legacy body has the same heading after its step. Smart aim is deferred.
8. **Magnetic homing.** `IgnoreRotation` maps to `BulletDefinition.IsMagnetic` (legacy `MagneticController`). It is a homing bullet, so the search, the target records and the corrections of the homing rules apply. With a target, each tick the velocity changes by `normalize(speed × normalize(L) − v) × speed × W × dt`. `L` is the target delta plus the target velocity × |delta| / speed. The thrust has full size every tick, so the speed jitters around `speed`. Without a target there is no thrust. A bullet with a direction (`HasDirection`, legacy `BulletShape.HasDirection`) searches in the 30° cone and turns its heading by `10 × angle to its velocity × dt`, with or without a target. A `Spark` or `Mine` searches all around (the nearest enemy wins) and never turns. Legacy measures the delta without the torus wrap; the core uses the nearest image. A correction re-runs the magnetic steering (`HomingSteering.Advance`).

## Bullet triggers

`BulletDefinition.Triggers` lists the gameplay triggers in legacy order (`BulletTriggerDefinition`): `Spawn` creates child bullets, `Detonate` makes the bullet detonate, `Field` adds a pull field ([Black hole pull](#black-hole-pull), item 7). Sound and visual triggers stay in the view ([Views](unity_integration.md#views), item 9). A trigger has one or more `BulletTriggerConditions`.

1. **Who runs them.** Only the owner of a bullet runs its spawn and `Detonate` triggers. Every device runs the `Created` and `Cooldown` fields; only the owner runs the `Hit` fields ([Black hole pull](#black-hole-pull), item 7). A receiver never derives a child: it adds each child from the owner's spawn record. A remote copy that this device removed by prediction therefore gets no children of its own.
2. **Conditions (legacy `Bullet`).** `Created` runs when the bullet is made. Every other condition runs at stage 12, before the bullet's removal:
   - `Hit` runs once per contact of the tick: the bullet's own stopping hit, a point-defense zap, or a hit that damages it (a missile). A contact that a remote device claimed counts once.
   - A `Death` removal (a stopping hit, or a missile shot down) runs `Destroyed`, then `Detonated` if `DetonateWhenDestroyed` (legacy default true).
   - An `Expiry` runs `Expired`, then `Destroyed`. A `Detonate` trigger among the `Expired` ones adds `Detonated`.
   - A `Disposal` (point defense) runs `Disarmed`.
   - A `Detonate` trigger on `Hit` stops a bullet that survives the contact (`Death`). On other conditions legacy ignores its result.
   - `Cooldown` (legacy `Bullet.UpdatePhysics`) runs after the `Hit` runs, from the tick of the bullet's first move, while it lives or expires in this tick. A `Death` or `Disposal` removal skips it. Stage 12 collects every bullet with a `Cooldown` trigger in every tick.
   - Cooldown timer (legacy `ActionWithCooldown`): a spawn trigger with a cooldown runs at most once per `CooldownTicks` per bullet, on any condition. The timer starts ready. Legacy `DetonateAction` has no timer, so a `Detonate` trigger has none.
3. **Children.** Child i of a `Spawn` trigger turns from the parent's heading by `Rotation + RotationSpan × r` and starts at its pattern offset in that frame (`BulletSpawnPattern`). Its velocity is speed × `StartingVelocityMultiplier` along its heading + the parent's velocity × the child's `ParentVelocityEffect`. The trigger's `RandomFactor` varies speed and lifetime by (r − 0.5) × factor each. All draws come from `CounterRandom` (`ChildSpawn`, the child's ID) in a fixed order: rotation, offset X, offset Y, speed, lifetime. A pattern of expressions (`ISpawnExpressions`) instead runs the trigger's `Rotation`, `OffsetX` and `OffsetY` for each child, as legacy `SpawnBulletsAction`; their `RANDOM` and `RANDOM_INT` calls draw from `CounterRandom` (`ChildSpawnExpression`, the child's ID) in call order, and a value that is not finite counts as 0. Only the owner evaluates them: the child record carries the launch pose.
4. **Identity and timing.** The ID is `CreateChild(parent bullet, spawn tick, trigger index, 0, sequence)`. A `Created` child of a stage 5 shot spawns at that tick and moves in it. A stage 12 child has the next tick as its spawn tick: it is created at stage 12, appears in that snapshot, and moves from the next tick, as a shot does. Homing steering starts after the first move. A child's own `Created` triggers run at once, so nesting stays in one tick; the mapper bounds the depth.
5. **Inherited fields.** A child takes owner, side, allegiance, the ship that fired its first ancestor (`ShipId`, so allegiance changes reach it) and that ship's device index (hits name it). `ParentId` is the parent bullet.
6. **Records.** The owner captures each child's spawn record before the parent's removal record, so the stream still names the parent. The record carries the launch pose. The receiver takes the parent's definition and velocity from its live copy, or from a store of remote bullets that can spawn children. An entry lives from its spawn record until the tick after its owner removal record applies. A late batch applies the removal (tick T) before the children (tick T + 1). The receiver moves a late child on a line from its spawn tick, as a late shot. The inherited velocity comes from the receiver's copy of the parent, as the shot velocity comes from its copy of the ship.
7. **Mapper.** `CoreWeaponMapper` maps legacy `BulletTriggerBuilder`: triggers in order, then the `OutOfAmmo` spawn triggers with the conditions of the spawn triggers that reached `MaxNestingLevel` (default 100). A child takes the legacy `CreateFactory` modifiers (power and size multipliers, trigger colour); its speed and range also scale by the area multiplier. Each child definition is built once per weapon. The rotation and offset expressions are sampled per child index: a `RANDOM` call becomes a span. With several calls, `RANDOM_INT` or a result that is not linear in the draw, the pattern keeps the expressions (`CoreSpawnExpressions`). `RANDOM_ONCE` draws as `RANDOM`, as legacy outside a seed scope. Inert reasons: a child the core cannot run gives its own reason; `too many child bullets` (over 1000 per weapon). A bullet with a gameplay trigger needs no damage effect (a carrier).
8. **Behaviour change** ([behaviour changes](behaviour_changes.md)). Legacy builds an `OutOfAmmo` `Detonate` with the `OutOfAmmo` condition itself, which runs once at creation, so it does nothing. The core gives it the same conditions as the `OutOfAmmo` spawn triggers. `ClusterMissile` (record 112) now detonates when it expires at its last nesting level. The old simulator keeps the legacy result.

9. **Beam triggers.** A legacy beam is a `Bullet`, so every beam (continuous, shot, charged) takes spawn and
   `Detonate` triggers on every condition; the mapper gives them as for a bullet, with `DetonateWhenDestroyed`.
   Legacy spawns at `Body.WorldPosition()`, which `RayCastCollider` moves to the ray's end each update. A `Created`
   child runs at stage 5, before the first ray: it starts at the muzzle along the barrel (`CreateBeam` sets the ray's
   end there). Every other child starts at the ray's end in the beam's direction. A stopped continuous beam runs
   `Expired` and `Destroyed`. A `Detonate` trigger on `Hit` removes the beam with `Death` (`Destroyed`, then
   `Detonated` with `DetonateWhenDestroyed`). Its continuous device lets it go without a weapon cooldown: legacy
   `ContinuousCannon` resets its timer only on a release, so a held key fires again when the barrel is ready. A copy
   takes the owner's `Death` record the same way. A charged beam's children take its charge. A beam's pull field
   sits at the ray's end ("Black hole pull").
10. **Shot beam contacts.** Stage 12 spawns Hit children at the ray endpoint in the beam's direction. Each trigger has a timer per beam;
   GreenLightning's one-second timer permits one cloud during its 0.1-second shot. The existing child record names
   the beam as parent. Receivers retain expired beam parents until their owner removal records permit pruning.
   `BeamDefinition.Impact = AllTargets` applies damage and effects once per target identity per shot.
   The ray still stops at the first body, including one already hit. A changed first body takes its own hit;
   HeavyLightning's half-second trigger timer prevents another set of sparks during that shot.

## Combination tests

`AmmunitionCombinationTests` (`Integration/Tests`, a Unity EditMode test: the mapper needs Unity types) checks that the core runs every combination of new-format ammunition that legacy runs.

1. **Records.** On four bodies (projectile, area, shot beam on a `Common` weapon, continuous beam) and three impact types, the generator builds one record per effect kind with one entry, two entries of the kind, and the kind beside `Damage`. It also builds one record per trigger condition and trigger effect (`SpawnBullet` with several `RANDOM` calls and `RANDOM_INT`, `Detonate`, `GravityField`). The records join the default database through `Database.Loader.Load`, with IDs from 900000.
2. **Mapping.** Each record goes through `CoreWeaponMapper`. A `CoreGap` reason fails, except the known gaps in `KnownGaps`. A `DataError` (for example `IgnoreShield` alone, which acts on nothing) or an `Intended` reason passes and names the reason.
3. **Battle.** Each mapped weapon fires for 1 s at a ship 12 units ahead. The ship launches a drone, which waits between them, and fires homing missiles back. The battle throws on a core defect (`Battle.ThrowOnDefect`). The case fails on an exception or when the weapon never fires.
4. **Known gaps.** `beam with impact HitFirstTarget` (every beam) and `beam with impact HitAllTargets` (continuous beams): legacy runs both.

## Area and over-time impact

`BulletDefinition.Impact` copies legacy `BulletImpactType`. A bullet that is neither a missile nor a `FirstTarget` bolt is a legacy area of effect (`IsArea`): it has the energy filter, point defense ignores it (legacy `PointDefenseCollisionAction`), and nothing damages it.

1. **`AllTargets`** (legacy `HitAllTargets`, `OnTriggerEnter`): a target unit counts when it enters the bullet (physics `Begin`), so a target that stays inside is hit once and a target that leaves and comes back is hit again. The bullet never stops at a hit. A missile with `AllTargets` flies through its targets (legacy builds no `DetonateAtTargetAction` for it).
2. **`OverTime`** (legacy `DamageOverTime`, `OnTriggerStay`): every step the bullet touches a target, the target takes one tick of its payload, × 0.02, once per bullet and target entity. A remote ship takes it as intervals ([Impact payload](#impact-payload), item 6); the records name shape 0, so an interval stays one contact while the bullet crosses the hull parts. A remote bullet target gets one record per tick, as a ray.
3. **Falloff.** A `DamageAmount` with `Falloff` (legacy `DamageWithFalloff`) and `RadialPushWithFalloff` scale by `clamp01((R + target scale − d) / R)`: R is half the bullet `Scale`, d the torus distance between the centres after the physics step, and the target scale is `ShipDefinition.Scale` (legacy `ModelScale`) or the target bullet's `Scale`. Stage 8 stores the factor in the candidate; the candidate damage is the total after the falloff.
4. **Radial push** (legacy `RadialPushAction`: `PushFromCenter`, `PullToCenter`, `PushFromCenterWithFalloff`): an impulse along the line from the bullet centre to the target's origin, negative toward the centre, added to `Push`. Legacy applies it at the bullet centre; that point lies on the same line, so applying it at the origin gives the same spin. Missiles are never pushed. A remote target gets it in the first hit record.
5. **Lifetime.** A positive `lifetime` (legacy `Body.Lifetime`) replaces range / speed; speed and range may then be 0. A child's random factor varies it as before.
6. **Attached bullets** (`AttachedToParent`): the bullet rides on its ship at the barrel pose (physics `AttachBullet`), without spread, recoil or velocity of its own. Each device attaches its copy to its own ship copy; a fire confirmation does not re-aim it. When the ship leaves (death, retreat, vanish), stage 12 removes the bullet with `Disposal` and runs none of its triggers ([behaviour changes](behaviour_changes.md)). A child cannot be attached: physics attaches bullets to bodies only.
7. **Mapper.** `CoreWeaponMapper` maps `HitAllTargets` and `DamageOverTime`, `DamageWithFalloff`, the three radial push effects, `Body.Lifetime` and `AttachedToParent`. A bullet without a prefab is the legacy area bullet: a circle of radius 0.5 × size. An area with effects scales its size by `AoeRadiusMultiplier` (legacy `BulletStats.BodySize`); `Scale` is that size. Push, falloff and a repeated damage type over time are ordinary payload entries ([Impact payload](#impact-payload)). Inert reasons: `bullet attached to a bullet`, `homing bullet attached to the parent`. No built-in ammunition uses them.
8. **Views.** A bullet without a prefab has no look of its own in legacy (its trigger effects draw it), so `CoreBulletVisuals` draws the legacy flash glow at the bullet's `Scale`, in its colour at half alpha, a placeholder look.

## Impact payload

Tests: `Core/Tests/ImpactPayloadTests.cs`; every other effect section tests its own kind.

1. **Model.** `BulletDefinition.Payload` and `BeamDefinition.Payload` hold one `ImpactPayload`: a list of `ImpactEntry`
   items in database order, one per legacy collision action (`BulletFactory.CreateCollisionBehaviour`). An entry has a
   kind (`ImpactKind`, one per `ImpactEffectType`; `Pull` and `PullToCenter` are pushes with a negative power), a power,
   a damage type, a factor and a falloff flag. The mapper applies the modifiers; a charge scales each entry
   (`ImpactEntry.WithCharge`). The definitions' scalar arguments (`damage`, `extraDamage`, `push`, `effects`, …) build a
   payload in a fixed order for tests and fixtures (`ImpactPayload.FromScalars`); a definition takes either.
2. **Delivery.** Every delivery takes the whole payload: a projectile, an area, a bullet over time, a beam bolt and a
   beam. A hit applies each entry once; over time, each tick, × 0.02 (legacy `CollisionData.TimeInterval`). Roll,
   teleport and the drone owner change act on contact entry only; the ramp acts over time only, and the Impulse effect
   on a hit only. `ImpactApplier` applies the payload to a ship, a drone or a shield; the other targets take the
   candidate's total damage and the contact's push (`ImpactApplier.ContactImpulse`).
3. **Order.** The applier walks the entries in order. Slow-down and roll change the velocity at once, as legacy does, so
   two slow-downs multiply and a slow-down after a roll also slows the roll. The pushes wait for the end of the contact,
   as the legacy `Impact` does.
4. **Damage.** The applier sums the damage per type and falloff flag before `AddPendingDamage`: the damage entries
   (`Damage`, `Siphon`, `Devour`), the Impulse effect, repair's hostile branch and the ramp. Each siphon heals from its
   own entry.
5. **Push over time.** Push and radial push over time act each tick, × 0.02. A beam rides on its ship: legacy
   `PushAction` reads its own velocity, which is zero, so a beam's push entries push nothing, and a radial push acts
   from the beam origin. A beam's falloff is around its origin, with `BeamDefinition.Scale` (the ammunition's body size,
   legacy `Body.WorldScale` without the ship's scale).
6. **Network.** A record names its payload entry (`ResolvedHit.Entry`), and the interval key includes it, so two entries
   of one kind over time are two intervals. A push over time is an interval with the signed power per second
   (`HitEffect.Push`, `RadialPush`); a damage or radial push interval with falloff carries the full rate and the
   `Falloff` flag. The target owner computes each tick from its copy of the attacker: the bullet's velocity, its
   centre or the beam origin, and the falloff; without a copy, the last falloff, and no push. Motion stays outside
   the correction replay; a falloff interval replays at the predicting device's present falloff. `SessionCodec` stays
   at version 13 before the first release.
7. **Mapper.** `CoreWeaponMapper` keeps database order and drops only what legacy drops: `ProgressiveDamage` on an
   impact that is not over time, and the Impulse effect over time (with a warning). It also drops `RestoreLifetime` on
   a beam, with a warning (only the owner could tell when such a beam expires). Inert: `restore lifetime without
   power`, an effect with a negative power where legacy has no sign (`… with negative power`), and an unknown effect.

## Drains and siphon

Tests: `Core/Tests/DrainTests.cs`.

1. **Model.** `EnergyDrain`, `ShieldDrain` and `Siphon` payload entries ([Impact payload](#impact-payload)). A hit applies each drain once at full power, without falloff (legacy actions); an `OverTime` bullet and a
   beam apply it per second, × 0.02 per tick. A charge scales the drains, not the siphon factor. Only ship and drone targets take
   them; a missile or a tail segment takes the damage only.
2. **Stage 9 and 10.** Stage 9 adds the drains to the target's `PendingEffects` beside its pending damage. Stage 10 (legacy
   `Impact.ApplyShield`, `ShipStats.ApplyDamage`) takes the shield drain from the shield first; the shield left absorbs damage,
   so a drain at least as large as the shield lets all damage reach the armor. The shield loses drain plus absorbed. The armor
   takes what passed less the repair. Energy gains its share first, then loses the drain, clamped at 0; the drain restarts its
   recharge delay. Several hits in one tick sum, so the order holds for the sum.
3. **Siphon** (legacy `SiphonHitPointsAction`). Each siphon entry heals from its own damage: the attacker's ship (`ShipId`, also
   for a child bullet) regains that damage × (1 − the target's armor resistance of its type, with its resistance share) ×
   `Siphon`, as a repair at stage 10, capped at its maximum. The target's shield does not reduce it (finding 7a, kept). Only the
   attacker's owner heals its own ship; a copy follows corrections.
4. **Network.** A drain on a remote target is its own hit record beside the damage records of the contact (`HitEffect`), with
   the drain as amount; over time, its own interval with the rate as amount, because the interval key includes the effect. The
   target owner applies it like damage; the attacker's copy takes it at once as a prediction, and the correction replay
   includes it. A drain makes no `Hit` event on the receiver.
5. **Mapper.** `DrainEnergy` (× `EffectPowerMultiplier`), `DrainShield` (× `DamageMultiplier`) and `SiphonHitPoints` (a damage
   effect × `DamageMultiplier`, with its `Factor`). A bullet or beam with only drains has no damage entry.

**Examples.** `EnergySiphon_M`: continuous beam, range 10, 5 energy per second; 1 energy damage and 20 energy drain per second. `EmpTorpedo_M_1`: its explosion child (size 6, 0.5 s, `HitAllTargets`) deals 10 energy damage with falloff, 100 energy drain and 250 shield drain. `VampiricRay_M`: continuous beam, range 10, 10 corrosive per second, siphon `Factor` 1.

| # | Situation | Result |
| --- | --- | --- |
| 1 | `EnergySiphon_M` touches an enemy ship | Each tick: energy − 0.4 and 0.02 energy damage (shield first). The drain restarts the target's energy recharge delay. Energy stops at 0; the rest of the drain is lost |
| 2 | The EMP explosion reaches a ship with shield 100 and energy 80, at half radius | One hit: energy 0, shield 0. The drain takes the shield first, so the damage (10 × falloff) reaches the armor. The drains have no falloff |
| 3 | In the same tick: the EMP hit and a bolt of 30 damage | The shield drain takes the shield first; the bolt meets the shield that is left |
| 4 | `VampiricRay_M` on a ship with kinetic, energy and heat resistance 20, 30 and 40 % | The target takes 10 corrosive per second (shield first). The attacker's ship regains 10 × (1 − 0.5 × 0.2) = 9 armor per second, capped at its maximum, also while the target's shield takes all of it |
| 5 | The siphon on a drone; on a tail segment or a missile | Drone: heal as row 4. Segment or missile: damage only, no heal |
| 6 | A drain on a tail segment | Nothing (legacy) |

## Slow-down and roll

Tests extend `Core/Tests/ImpactEffectTests.cs`, `DrainTests.cs`, and `Runtime/Tests/SessionCodecTests.cs`.

1. **Mapping and weight.** `SlowDown` and `Roll` entries use `EffectPowerMultiplier` and scale with charge.
   Neither uses damage falloff. `ShipDefinition.Mass` comes from the same
   `stats.Weight` as legacy bodies, for ships and drones. Its 0.01 minimum is below the built-in weight floor of 0.05.
2. **Slow-down.** Stage 9 scales velocity and angular velocity by `1 - min(1, power / sqrt(mass))`, before push.
   Over-time bullets and beams use `power * 0.02` each tick. Separate contacts multiply separately.
   A web of power 4 on mass 16 applies 0.98 each tick: about 36.4% remains after 50 ticks without engine input.
3. **Roll.** On contact entry, add `power / sqrt(mass) * 180` degrees/s in the current spin direction.
   Zero spin starts counter-clockwise. Physics receives radians through `SetAngularVelocity`.
   Two reused sets of attacker/target pairs prevent repeated kicks during sustained contact. Leaving and returning
   starts a new contact. Both motion effects ignore missiles and tail segments (the approved minimal Roll port).
4. **Network.** Version 11's `HitEffect` field holds `SlowDown` and `Roll`, one record per entry.
   A slow-down record precedes the damage record carrying push. Its amount is power, or power per second for an interval.
   Roll is a discrete record carrying a positive degrees/s change; the receiver chooses its own spin direction.
   The target owner applies both on arrival. Missed slow-down ticks compound the per-tick multiplier against current
   velocity; they do not replay intervening engine inputs. Motion effects make no remote damage event and stay outside
   resource correction replay. Existing velocity corrections handle motion; they do not reconstruct contact history.
5. **Several entries.** Several slow-downs and a slow-down after a roll act in payload order
   ([Impact payload](#impact-payload), item 3). No built-in ammunition uses either combination.

**Examples.** `StasisField_M_1`: bolt, speed 10, range 20, 4 energy damage, `SlowDown` 3. `PlasmaWeb_M_1`: a `Manageable` bomb; its web (size 8, 10 s) deals 8 heat and `SlowDown` 4 per second. `SingularityCannon_M_1`: bolt, speed 16, 5 energy damage, `Roll` 1.25. The weight is the legacy body weight.

| # | Situation | Result |
| --- | --- | --- |
| 1 | A `StasisField_M_1` bolt hits a ship of weight 36 | Velocity and spin × (1 − 3 / 6) = × 0.5 at the hit tick |
| 2 | The same bolt hits a ship of weight 9 or less | The ship stops (factor 0) |
| 3 | A ship of weight 16 stays in the web | Each tick × (1 − 4 × 0.02 / 4) = × 0.98: about 36 % of its speed is left after 1 s. Its engine still pushes |
| 4 | A `SingularityCannon_M_1` bolt hits a ship of weight 16 that spins clockwise | Spin + 1.25 / 4 × 180 = 56.25°/s more, clockwise. A ship that does not spin starts at 56.25°/s counter-clockwise |
| 5 | The target is a missile or a tail segment | Neither effect acts (legacy `Roll` turns any body) |
| 6 | One hit with slow-down and push | Slow-down first, then the push: legacy runs the actions before `Affect` applies the impulse |

## Progressive damage

Tests: `Core/Tests/ProgressiveDamageTests.cs` and `Runtime/Tests/SessionCodecTests.cs`.

1. **Rule.** Legacy `ProgressiveDamageAction` over time: a `ProgressiveDamage` entry, its power (× `DamageMultiplier`,
   × charge) and its ramp time (the effect's `Factor`, unchanged by charge). Contact tick k deals
   `power × min(1, k × 0.02 / ramp time) × 0.02` more damage of the entry's type; tick 0 deals none (legacy `IsNew`).
   Each entry has its own ramp.
2. **Contact.** A beam's contact is the first body on the ray. `BulletEntity.RampTargetId` and `RampTick` hold it. A
   tick without an accepted contact, another first body or a new beam starts again at k = 0. Another hull part of the
   same ship keeps the contact. A bullet over time keeps one contact per target (`BulletEntity.Ramps`), unlike legacy
   ([behaviour changes](behaviour_changes.md)). No built-in ammunition has a ramp on a bullet.
3. **Any target.** Stage 6 adds the ramp to the ray candidate's damage. A ship, a drone, a missile and a tail segment
   take it, as legacy adds it to the target's impact. The resolver walk counts it, so the ramp can stop a missile.
4. **Network.** A remote ship target gets a `ProgressiveDamage` interval beside the damage interval: the full ramp per
   second as amount, the beam's damage type, shape 0 and `ResolvedHit.RampTime`. The target owner counts k from the
   interval's first local tick, so a late start record catches up the ramp, not a flat rate. The correction replay uses
   the same closed form (`ImpactPayload.RampDamage`). `SessionCodec` version 11 writes the ramp time (32-bit float) after
   the effect of this record only. A bullet or segment target gets the ramp inside its contact's damage, as before.
5. **Mapper.** A non-over-time impact ignores the effect, as legacy. A ramp of another type, several ramps and a ramp
   on a bullet over time are ordinary entries; no built-in ammunition has any of them. A beam with the ramp only deals
   no fixed damage.

**Examples.** `LaserBeam_L_2` (`HeavyLaserBeam`): continuous beam, range 20, 50 heat per second; `ProgressiveDamage` 50 heat per second over `Factor` 3 s.

| # | Situation | Result |
| --- | --- | --- |
| 1 | The beam touches a ship from tick T | At T: 50 per second only. From T + 1: 50 + 50 × min(1, t / 3) per second, t = (tick − T) × 0.02 s. From T + 150: 100 per second |
| 2 | The beam moves to another target, or loses the contact for one tick | The ramp restarts at the new contact |
| 3 | The key is released and pressed again | A new beam; the ramp starts at 0 |
| 4 | `ProgressiveDamage` on an impact that is not over time | Ignored, as legacy. No built-in user |

## Restore lifetime

Tests: `Core/Tests/RestoreLifetimeTests.cs`.

1. **Spawn.** Legacy `Lifetime.Take(Max × Factor)`: `ImpactPayload.LifetimeLoss` (the sum of the entries' `Factor`s) is
   spent at creation. `BulletDefinition.SpawnLifetimeTicks` flies `After(lifetime × (1 − LifetimeLoss))` ticks, after the random
   factor. `BulletEntity.LifetimeCapTicks` keeps `After(lifetime)`, the full lifetime.
2. **Restore.** Legacy `RestoreLifeAction`: an accepted contact with a ship or a drone moves `ExpiryTick` back by
   `ImpactPayload.Restore` (the sum of the entries' powers) ticks per tick over time, or `Restore` seconds once per hit. The expiry stops at
   `tick + LifetimeCapTicks − 1`, a full lifetime from the contact tick. A missile or a tail segment restores nothing.
3. **Fractions.** A restore that is not a whole number of ticks keeps its fraction in `BulletEntity.RestoreCarry` for
   the next contact. The cap clears it. No built-in power has a fraction.
4. **Owner only.** Stage 9 restores on the attacker's owner, before stage 11 checks the expiry. A copy has
   `BulletDefinition.HasOwnerLifetime`, as an aura: it never expires by itself and leaves with the owner's removal
   record. A late spawn record of such a bullet, or of such a child, is never skipped as expired. No record is new.
5. **Charge.** Legacy reads the raw power, so a charge scales neither `Restore` nor `LifetimeLoss`.
6. **Mapper.** Several restore entries sum, as legacy takes each loss and each restore. A beam drops the effect
   with a warning, neither losing nor restoring lifetime ([behaviour changes](behaviour_changes.md)). Inert, mods
   only: `restore lifetime without power` (legacy `Lifetime.Restore` gives back the full lifetime at power 0), `aura
   with restore lifetime` (the aura's size follows its renewed lifetime). The core definitions reject a beam or an aura
   with the effect.

**Examples.** `Parasite`: magnetic homing missile, speed 15, hit points 25, lifetime 12 s; over time 15 corrosive and `SlowDown` 2.5 per second; `RestoreLifetime` 3, `Factor` 0.75. `ParasiteBig`: lifetime 16 s, `RestoreLifetime` 5, `Factor` 0.8.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Spawn | 12 × (1 − 0.75) = 3 s left: expiry at spawn + 150 ticks. `ParasiteBig`: 3.2 s (160 ticks) |
| 2 | Each tick in contact with a ship or a drone | Expiry + 3 ticks (3 s per second). The expiry is at most 600 ticks after the current tick. `ParasiteBig`: + 5 ticks, at most 800 |
| 3 | No contact | It expires 3 s after the spawn |
| 4 | Contact with a missile or a tail segment | Damage only, no restore |
| 5 | Power 2.5 over time | 2, 3, 2, 3 ticks: the fraction carries to the next contact |

## Friendly fire and repair

1. **Contacts.** `BulletDefinition.FriendlyFire` and `BeamDefinition.FriendlyFire` select a neutral collision filter.
   `CoreWeaponMapper` sets it from the ammunition's `Body.FriendlyFire` or the weapon's
   `WeaponStatModifier.ForceFriendlyFire` (Frontier's Berserker perk); a child bullet inherits the modifier.
   The bullet keeps its firing ship's allegiance for repair and recharge. Rays and projectile contacts exclude
   the firing ship, its drones, its tail and its bullets. Another ship of the same network owner remains a target.
   Friendly rays grow their reusable hit buffer on overflow, so excluded units cannot hide the next valid target.
2. **Repair.** An allied ship or drone receives a `Repair` entry's power, without resistance. Stage 10 nets it against
   armor damage before the death check and caps armor at its maximum. A hostile target takes the entry's factor as
   damage of its type, shield first. An allied missile blocks the ray but receives no repair. A hostile missile
   or tail segment takes the damage branch; neither receives repair or recharge.
3. **Recharge.** Allied shield and energy gains net against their respective drains. Shield recharge reduces the
   final shield loss, but does not add shield for this tick's damage absorption, as in legacy `Impact.ApplyShield`.
   Enemy recharge effects become drains. Repair and shield powers use the damage multiplier; energy powers use
   the effect-power multiplier and energy-cost multiplier on both branches. A nonpositive `Factor` reads as 1.
   Charge scales every power. Repairs of several damage types are separate entries; no built-in ammunition has them.
4. **Network.** The core accepts several owners on one side, and allegiance can change during battle. A remote ally
   therefore needs records: `Repair`, `EnergyRecharge` and `ShieldRecharge`, each with its own over-time interval.
   The target owner applies them; the firing owner's copy predicts them and replays unacknowledged gains after
   corrections. The interval key includes damage type, so ordinary damage and repair's hostile damage remain separate.
5. **AI.** `FindDamagedAlly` selects the nearest allied roster ship at or below 99% armor, excluding itself and drones.
   This follows the approved example; legacy searched below 75% and retained targets up to 99%. The range is the
   attack range plus `max(5, LimitedRange)`, centered on the live mothership or the searching ship. Defensive drones
   use one quarter of `LimitedRange` before the minimum. The search skips the mothership, as legacy does; another
   node can select it. The existing search/change cooldowns remain. `MainTargetIsAlly` requires a live allied target;
   `MainTargetLowHp` compares its armor fraction strictly below `MinValue`.

**Examples.** `RepairBeam_M_1` (component 202, ammunition `RepairRay`): continuous beam, range 8, 5 energy per second; `Repair` 20 heat, `Factor` 0.2; friendly fire. `ChargerBeam`: continuous beam, range 15; `RechargeShield` 120 and `RechargeEnergy` 20 per second, `Factor` 2; friendly fire.

| # | Situation | Result |
| --- | --- | --- |
| 1 | The beam touches an allied ship | Its armor + 20 per second (no resistance), capped at its maximum. The repair nets against damage in the same tick |
| 2 | The beam touches an enemy ship | 20 × 0.2 = 4 heat damage per second, shield first |
| 3 | The owner ship, its drones or its bullets lie on the ray | The ray passes through them (legacy `Source` rule) |
| 4 | An allied drone | Repaired as row 1 |
| 5 | A missile is the first body on the ray | The ray stops there. A hostile missile takes 20 × 0.2 = 4 heat damage per second; an allied missile takes nothing (legacy) |
| 6 | `ChargerBeam` on an ally; on an enemy | Ally: shield + 120 and energy + 20 × energy cost multiplier per second. Enemy: shield − 240 and energy − 40 per second |
| 7 | AI `FindDamagedAlly` | An allied ship (not a drone) with armor at most 99 %, by item 5. Trees: `Ship.Support`, `Drone`, `DefensiveDrone` (behaviors 126, 127, 144) |

## Shield bypass and CircularSaw

An `IgnoreShield` entry skips shield absorption for every damage of its payload only.

1. **Damage.** Each ship accumulates bypass damage separately by damage type. Stage 10 applies ordinary damage to the shield first.
   Bypass damage then joins the remainder before armor resistance, energy absorption, repair and energy drain.
   An ordinary bolt and a saw in one tick therefore keep separate shield behavior. Missile and tail damage stay unchanged.
2. **Shape.** `BulletDefinition.CircleCenter` gives the collision circle's local center at full size.
   The mapper gives CircularSaw radius `0.5 × size` and center `(0.4 × size, 0)`.
   An aura scales both through `PhysicsWorld.SetBulletCircle`, including collision bounds and queries.
   A charged copy scales both too. The sprite uses the same center and aura growth.
3. **Network.** `DamageIgnoringShield` preserves each damage type and any projectile push.
   `ProgressiveDamageIgnoringShield` preserves bypass when a beam also has a progressive ramp.
   Both receiver damage and correction replay keep bypass separate from ordinary damage.
   `SessionCodec` version 12 retains four effect bits; version 11 batches are rejected.
4. **Checks.** `ShieldBypassTests` covers growth, release, mixed hits, resistance, energy absorption, charge, missile damage and network replay.
   Physics tests cover rotation, wrapping and query bounds. Tail, progressive-ramp and codec tests also cover bypass.

## Growing waves

`WaveDefinition` describes the legacy arc from `BulletPrefab.Margins` and `Deformation`.

1. **Geometry.** Eight points sample `(cos a − 1, sin a)` for angles between `−A` and `A`.
   `A = π/2 × (1 − Margins)`. The wings trail behind the bullet origin.
   The polygon has a short leading chord; the approved approximation differs by less than 0.14 units for built-in waves.
   `PhysicsWorld.SetBulletPolygonScale` scales a private copy about the origin and refreshes its collision and query bounds.
   It preserves shared geometry and normals, and allocates nothing after the first scale call.
2. **Timing.** Stage 5 scales the arc by `BodySize × (1 + Deformation × clamp01(elapsed / lifetime))`.
   The spawn tick has zero elapsed time. `FlightLifetime` stores exact seconds, including charge and random variation.
   Confirmation and identity adoption update this lifetime. Late records use their original spawn tick.
3. **Contacts.** The existing `AllTargets` path hits each target once per contact entry.
   Growth can reach additional targets. Separation permits another hit on re-entry.
4. **View and network.** Snapshot `WaveScale` drives a local arc line at the projectile pose.
   Ship shots and children derive the same growth on each owner; the wire format stays unchanged.
   `EnergyWave` and `EnergyWaveL` map. Satellite `IronBall` maps too.
5. **Checks.** `WaveTests` covers dimensions, two targets, re-entry, charge, and late ship and child records.
   Physics tests cover scaled query bounds, rotation, torus wrapping, shared templates and reused bullet slots.

## Parametric bullets

`BulletDefinition.Path` (`IParametricPath`) carries the formulas of legacy `BulletController_Parametric`; `ParametricMotion` runs them. [Behaviour changes](behaviour_changes.md) lists the approved differences.

1. **Path.** The pose at the end of tick k is the anchor plus the path at t = (k − anchor tick) × 0.02. The offset `(X, Y)` turns with the anchor angle, `Rotation` adds to the anchor angle, and `Size` scales the circle. The anchor is the launch pose, and the anchor tick is the spawn tick. The bullet spawns without velocity and ignores `ParentVelocityEffect` (legacy cancels the velocity).
2. **First tick.** The spawn applies the path at t = 0 at once (legacy `BulletFactory` runs the controller at creation). Stage 4 of each later tick turns the bullet and sets its velocity to the torus distance to the next pose / 0.02, so physics sweeps the line. Push, Impulse, momentum damage and child bullets read this velocity.
3. **Size.** The circle takes `Radius` × |Size| and `CircleCenter` × Size, so a negative size mirrors it. A size whose radius is below 1e-4 u, or that is not finite, hides the bullet: its filter pairs with nothing, point defense and the gravity wave skip it, its circle keeps the last size, and the snapshot `SizeFactor` is 0. The falloff and the target scale use `Scale` × |Size| (`BulletEntity.Scale`). An offset, an angle or a length that is not finite keeps the last value.
4. **Recoil.** The usual recoil ([Bullets and cannon](#bullets-and-cannon), item 6): it comes from the definition's speed and `ParentVelocityEffect`, not from the zero velocity.
5. **Random.** `RANDOM` draws from `CounterRandom` (`ParametricRandom`: match seed, bullet ID, tick) in call order. `RANDOM_ONCE` takes its seed from `CounterRandom` (`ParametricOnce`, tick 0) and one formula number per formula (X 0, Y 1, Rotation 2, Size 3, Length 4). Both devices get the same values.
6. **Beam shape.** A beam shape with a speed grows and launches as any beam bolt ([Beams](#beams), item 13). Its anchor tick is the tick after the launch, and its anchor is its pose then. From that tick its velocity is the path velocity, and its ray is min(`Length(t)`, remaining lifetime × speed). A beam shape without a speed has no growth (legacy adds no `MovingBeamController`): the path gives its ray from the spawn tick, so it has a ray in the spawn tick. The size changes only the view of a bolt, because its body touches nothing.
7. **Attached.** The anchor of an `AttachedToParent` bullet is its barrel pose on the carrier. Stage 4 moves its local pose (`PhysicsWorld.MoveAttachedBullet`), so physics sweeps it on the carrier, and the bullet keeps the velocity of that sweep for the step. An aiming barrel moves the anchor at stage 5; legacy makes the bullet a child of its weapon platform.
8. **Network.** No new record and no corrections. A copy computes the path from the spawn tick, the owner's launch pose and the bullet ID. A late record (stage 1) places the bullet at the pose of the end of the last tick, and stage 4 moves it on; a late bolt after its launch finds its anchor on its line. A re-aimed copy restarts the path from the owner's launch.
9. **Mapper.** `CoreParametricPath` (Integration) evaluates the database formulas, converts `Rotation` to radians and draws `RANDOM` through `RandomSourceScope`. Its constructor runs each formula once inside `RandomStateSource.Probe`, so no battle tick compiles a formula. One battle thread at a time evaluates the formulas, because the generated formulas keep their argument in a field; a background battle during an online duel would break this rule. Inert: `parametric wave`.
10. **Checks.** `ParametricTests` covers the pose per tick, t = 0 in the spawn tick, the sweep, push, recoil, size, values that are not finite, random values, both beam forms, the orbit, and a copy on time and late. `JointTests.AttachedBulletMovesOnItsParentAlongASweep` covers the physics.

## Teleport impacts

A `Teleport` entry carries the raw distance; weapon modifiers and charge do not scale it.
`QuantumRiftTorpedo` maps its carrier and the `QuantumRift` child: 50 impact damage and a 100-unit teleport.

1. **Targets.** Ships and drones move along their current heading, with torus wrapping. Their linear velocity clears; spin stays.
   `ShipDefinition.TeleportImmune` excludes the database's `Starbase` and `Special` types. They still take damage, as do missiles.
2. **Contact.** Teleport runs once on entry, including over-time contacts; separation allows another teleport.
   The landing is exact, without a free-space search. `PhysicsWorld.TeleportGroup` moves all attached hinge bodies with their offsets intact.
   Tail segments retain their velocities. Bullets attached to a moved body follow it through the physics attachment path.
3. **Tail hits.** A direct hit destroys a destroyable segment and detaches those behind it, which expire after five seconds.
   Fixed segments 1 and 2 take the hit as ordinary damage, as legacy `FixedWormSegment.Affect` ignores the destruction flag.
   The legacy head-rebuild rule stays (wait `1.5 × Cooldown`, then a segment every 0.5 seconds); no built-in path reaches it.
4. **Network.** `HitEffect.Teleport` carries distance in a discrete hit record. Only the target owner moves the ship; copies follow corrections.
   Predicting the jump would let an older correction return the target to the rift and cause another entry hit.
   Teleport never enters resource correction replay. Segment contacts carry the same effect with `TargetIsBullet`; the owner destroys the segment.
   Either device can report a segment contact; the existing contact ledger prevents duplicate application.
   `SessionCodec` version 13 retains four effect bits and rejects earlier versions. No new correction fields are needed.
5. **Checks.** `TeleportTests` covers the six target cases, heading, wrapping, spin, contact re-entry, charge, head rebuild, and remote delivery.
   `SessionCodecTests` covers ship and segment records and rejects teleport intervals or typed damage records.
   Visual flashes remain outside this phase's scope.

## Black hole pull

A pull field (legacy `GravityField`) has a radius R and an acceleration a. The mapper gives each field as a field trigger (item 7); `BulletDefinition.PullRadius` and `PullAcceleration` hold one more field for definitions built in code. `PullFields` (`Bullets/PullFields.cs`) runs them.

1. **Pull.** At the start of stage 4, each field adds `a × (1 − d / R) × dt` toward its centre to a unit's velocity. `d` is the distance between the centres. The change does not depend on mass, and it is 0 at the radius and beyond. Engines, steering and ramming then see the pulled velocity. A charge leaves both values.
2. **Targets.** A circle query with the field's own bullet filter finds them, so friendly fire decides the allegiance. With friendly fire, the firing ship, its drones and its bullets are not pulled (`BulletStore.CollectHits` rules). Ships, drones, decoys, asteroids and free bullets are pulled; a shield or several hull parts count once. Beams, beam bolts, zones, attached bullets, tail segments, repair bots and satellites are not. An energy filter skips every energy bolt, so only missiles are pulled among bullets.
3. **Turn.** A pulled bullet that does not home turns toward its new velocity after every query. Homing steering keeps its own heading.
4. **Order.** Fields run in entity ID order, so a unit in two fields sums the changes in one order.
5. **Network.** No records: each peer pulls every unit it simulates; copies follow corrections. A copy has no `Hit` fields (rule 7), so a remote unit feels them only through its owner's corrections.
6. **Checks.** `BlackHoleTests` covers mass, the radius, the step, friendly fire, asteroids, missiles and bolts, attached and homing bullets, two fields, a removed field and the field triggers. `BeamTriggerTests` covers a beam's field.
7. **Field triggers** (legacy `CreateGravitationAction`). `BulletTriggerDefinition.Field` adds fields of its radius and acceleration to a bullet or a beam; a beam's field is at its ray end and uses the beam's energy filter. `Created` adds one field for the bullet's life. Each `Hit` run adds one, on the owner only (`BulletEntity.FieldHits`). A `Cooldown` field adds one at stage 12 of the spawn tick and then one every period (every tick without a cooldown); every peer counts these from the ticks (`CooldownRuns`). Legacy fields never end before their bullet, so n fields of one trigger pull as one field with n × the acceleration. Each field acts from the next stage 4.

A `Devour` entry gives a bullet or a beam the legacy `Devour` target rules, on each impact. A beam never collapses: it ends with its lifetime or its device.

1. **Ships.** A ship takes the damage and the teleport; through a shield contact too (legacy `TeleportAction` moves the shield's ship). A starbase or `Special` ship (`TeleportImmune`) takes the damage, and the bullet stops at it (collapses).
2. **Kills.** A drone or decoy dies, without damage. A bullet takes at least its full hit points as damage, so it dies as by any other damage. The black hole flies on.
3. **Parts of a ship.** Tail segments, repair bots and destructible satellites take the damage only. The teleport destroys no segment either. A part can still die of the damage, by its own rules.
4. **Asteroids.** An asteroid dies, and the black hole flies on (legacy `DevourAction`).
5. **Collapse.** `BulletStore.CollectHits` makes the contact on a starbase or `Special` ship not pass through. The resolver stops the bullet there, and stage 9 removes it with `Death`, so its `Destroyed` and `Detonated` triggers run. The built-in black hole has none.
6. **Network.** A drone follows the ship rule: the black hole's owner kills a local drone, or sends a `HitEffect.Devour` ship record. A decoy follows the contact rule: its owner kills it at the first copy it sees, and a local black hole sends a `Devour` contact record to a remote owner. Bullets and the parts of a ship use the ordinary damage records. Asteroids are local only. Corrections never replay `Devour`.
7. **Checks.** `BlackHoleTests` covers each target, the shield teleport, the collapse, segments, bots and satellites that only take damage, and the remote drone and decoy. `SessionCodecTests` covers the `Devour` record.

`CoreWeaponMapper` maps both, so `BlackHole_M_1` runs on the core.

1. **Pull.** Each `GravityField` trigger becomes a field trigger with radius `Size` × `AoeRadiusMultiplier` and acceleration `PowerMultiplier`, on bullets and beams, on any number of triggers. The power takes no multiplier (legacy multiplies it by `AoeRadiusMultiplier`). The built-in black hole (ammunition 146) has `PowerMultiplier` 30. Legacy wraps the field in its cooldown on `Cooldown` only. An `OutOfAmmo` field counts as `Created`, as legacy maps its condition to none. A field on `Destroyed`, `Expired`, `Detonated` or `Disarmed` is dropped: legacy attaches it to the dying bullet, so it ends with it. The trigger counts as a gameplay trigger, so a bullet with only a field is valid.
2. **Devour.** The effect power × `DamageMultiplier` is a `Devour` entry: damage of the effect's damage type, beside any other entry.
3. **Shape.** `BulletShape.BlackHole` has a circle of radius `BulletPrefab.Margins` at body size 1; a record with `Margins` 0 keeps the legacy `WormHole` circle, 0.2 (`CoreWeaponMapper.BlackHoleRadius`). Legacy ignores `Margins` and always uses 0.2.
4. **Inert.** No field makes a weapon inert. `Devour` on any impact and beside other damage is an ordinary payload entry: a drone, a decoy or a bullet it kills takes no other damage, as legacy.

The core view of the black hole (legacy keeps its particles).

1. **Horizon.** `BulletViewKind.BlackHole` loads `Bullets/BlackHole`: a quad with the procedural shader `CombatView/BlackHoleHorizon` (black disc, thin glow ring, no texture). `BlackHoleView` keeps the legacy growth: it grows in after the spawn and shrinks to half with its life. The ring takes the look's main colour. The quad scales so that the material's disc (`_HorizonRadius`, 0.4 of the quad half size) has the collider radius: the mapper passes its resolved `Margins` in the look.
2. **Lens.** `BattleRenderer` passes the 4 drawn black holes nearest to the camera centre to the global array `_BlackHoleLenses` (x, y, radius², Re² in Unity units) and turns on the global keyword `BLACK_HOLE_LENS`. The lens radius is the drawn root scale × growth × `BlackHoleView._lensRadius`. The Einstein radius Re is `_lensStrength` × the lens radius. `BulletPrefab.Size` replaces `_lensRadius` and `Deformation` replaces `_lensStrength` (its absolute value); a `Size` of 0.01 (the database minimum, an unset field) or a `Deformation` of 0 keeps the prefab's value. The renderer reads both fields every frame, so an instance edited in Play mode bends at once. `Dispose` turns the keyword off.
3. **Background.** `CombatBackground` and `CombatBackgroundHQ` (each game's `Resources/Materials`, with `BlackHoleLens.cginc`) move each layer's sample point toward the lens centre by Re² / r, faded to 0 at the lens radius. Only the background bends; ships, bullets and effects do not. The lens uses no screen copy (`GrabPass`), so it works on every platform.
4. **Other games.** A game without `Bullets/BlackHole` or the lens shaders draws no black hole view and no lens; `Tools/Combat/Check View Prefabs` reports the missing prefab.

Every death has a `DeathEffect`: `Normal`, or `None` for no explosion, wreck or explosion sound. It is presentation only: results, the setup hash and replays do not change, and the reason stays `Death`.

1. **Events.** `Removal` (ships, drones, decoys), `AuxiliaryRemoval` (tail segments and repair bots that leave with their ship) and `AsteroidRemoval` carry it.
2. **Silent deaths.** A drone, decoy or asteroid that a black hole devours. A ship that dies in a tick in which a black hole (a `Devour` bullet) damaged it: `ShipEntity.DevourDamageTick`, set by the local contact or by a remote damage record from this device's copy of the hole. A detonated ship: its burst is the only visual. A `None` request wins over a `Normal` one in the same tick.
3. **Network.** The owner's `Killed` roster record and its `Death` removal record carry a silent flag ([wire format](runtime_session.md#session-wire-format-and-corrections)). A ship whose owner has no copy of the remote hole keeps `Normal`.
4. **Checks.** `BlackHoleTests` covers the drone, decoy, asteroid, a ship that the hole kills, a later death and the remote drone. `GateDeviceTests` covers the detonated ship and its copy. `SessionCodecTests` covers both flags.
5. **Silent view.** `BattleRenderer.RemoveShip` and `RemoveAuxiliary` play no explosion, wreck or sound for `None`, and a silent ship's satellites do not explode. `CoreBattleHost` plays no asteroid explosion for `None`.
6. **Shrink.** `DevourEffects` (`CombatView/Scripts/Views`) draws what a black hole sucks in. At a black hole's `Hit` on a ship, drone or decoy, it copies the target's enabled sprites, dead or alive: a survivor teleports, and a dead one disappears. A teleport-immune ship (`AddShip`'s `teleportImmune`) does not shrink. The host detaches a devoured asteroid's own root (`CoreAsteroids.Detach`). Each item moves to the hole's current centre, shrinks by (1 − t)² and makes one turn over `BlackHoleView._devourTime` (0.4 s). The satellites of a ship that dies while its copy shrinks shrink into the same hole.
7. **Collapse.** A black hole removed with `Death` or `Expiry` stays at its last pose (`BattleRenderer.UpdateCollapses`). It waits while `DevourEffects` still holds something of it, so an asteroid shrinks first. Then its growth falls to 0 over `BlackHoleView._collapseTime` (0.5 s), slowly at first, and its view goes back to the pool. Its removal triggers run at once. The lens reads collapsing holes too, so it shrinks with the hole. Other removal reasons release the view at once.

## Capture and crazy drones

The mapper supports `CaptureDrones` and `DriveDronesCrazy`, including capture-only ammunition.
Charge and weapon modifiers leave these flags unchanged. `DroneControl_M` and `EmpBomb` now map.

1. **Targets.** Both effects act on drones and missiles, once per new contact. Ships and tail segments ignore them.
   A `HitFirstTarget` projectile still stops on a ship. EMP drains remain independent of its ownership effect.
2. **Drone ownership.** Capture applies the source's allegiance and makes the source ship the mothership.
   Crazy sets `Undefined` and removes the mothership. `ShipEntity.MothershipOverride` carries this change into `ShipState`.
   A null override retains the original bay association; an explicit null entity means no mothership.
   The original bay keeps counting the drone. Its roster side, network owner and identity do not change.
3. **AI and source protection.** The drone context reads the override and updates its mothership and roster deployment.
   EMP can remove an owner, and capture can restore one. Mothership nodes then use the new ship.
   Friendly-fire source protection uses that same link, so the firer's current drones remain safe.
4. **Missiles.** Ownership changes update allegiance, collision filters and the physics owner group, then restart homing search.
   `BulletEntity.AllegianceOwner` overrides the original firing ship for allegiance and source protection; child bullets inherit it.
   Spawn identity and source weapon stay intact. Crazy missiles have no source immunity.
5. **Network and credit.** `HasRemoteOwners` disables both ownership effects, preserving all other ammunition effects.
   No network record changes. The core keeps no kill credit, including for captured drones.
6. **Checks.** `DroneControlTests` covers capture, EMP, source protection, missile search, contact entry, charge and remote-owner exclusion.
   `TargetNodeTests` covers EMP, recapture and the new mothership's death through the live snapshot.

## Harpoons

`EnergySiphonHarpoon` and `DotHarpoon` map to continuous cannons with `BulletDefinition.IsHarpoon`.
The hook uses a circle with radius 0.5 × body size. `Harpoons` owns attachment and break decisions.

1. **Free flight.** `BulletDef.MaxOwnerDistance` caps the sweep endpoint at range from the firing ship, before contact queries.
   The hook stops at the rope length, including across the arena seam. Capture changes collision ownership, but preserves the rope anchor.
2. **Attachment.** The first ship, drone or tail segment contact becomes the target at the next stage 4.
   The hook follows that body's local attachment point. A rope joins the firing ship to that point, with connected-body contacts enabled.
   The solver pulls both bodies according to their masses. The hook has no separate solver mass.
3. **Damage and lifetime.** Attached hooks use the existing over-time contact path for damage and energy drain.
   Holding the key renews the hook's lifetime. After release, it expires 0.5 seconds after its last renewal.
   Zero-cost continuous weapons launch and renew at zero energy or zero capacity: `ResourcePool` passes every free cost.
   Point defense or lethal projectile damage removes the hook and rope. Removing the firing ship disposes of both without triggers.
4. **Break and target loss.** Above range × √1.5, the owner removes the rope and detonates the hook.
   A missing target, or one with contacts disabled, frees the hook. It can attach again while its weapon keeps it alive.
5. **Network.** Existing `MissileTarget` records carry sticks, segment targets and null-target detachments; the codec does not change.
   Both copies run the rope solver. Ship corrections move its anchors. A hook copy waits for the owner's removal record, including after nominal expiry.
   As with sticky mines, a delayed stick record uses the copy's current hook pose; a live duel remains untested.
6. **AI and view.** `BulletState.AttachedTargetId` exposes the attachment to `HoldHarpoon`.
   The node holds an enemy ship and retains the key for 0.5 seconds after losing it, using the legacy shared timer.
   It ignores drones, tail segments and allies. Normal attack selection skips a harpoon with an active hook.
   `BattleRenderer` draws the hook sprite and an interpolated rope to its firing ship, using the nearest arena image.
7. **Checks.** `HarpoonTests` covers flight, seams, attachment, damage, drain, mass response, break, expiry, destruction, cleanup and remote records.
   `BulletTests` checks that the capped sweep cannot hit beyond range. `ActionNodeTests` checks holding and delayed release.

## Hull auto-aiming barrels

Phase 5, steps 12a–12b. `BarrelDefinition` holds the rest muzzle, mount angle, half-arc, turn speed and rotating muzzle offset.
`BarrelAiming` owns target search, lead, turn limits and idle catch-up. Angles and speeds use radians.

1. Each ship has separate state per barrel. All weapons on one barrel share its target and angle.
2. Turrets search each tick. Other auto-aiming barrels search at creation, before shots and when the pilot requests a search.
3. Search excludes allies and `TargetPriority.None`. It scores priority, distance and size, preferring reachable targets over fallbacks.
   Fallbacks can be outside the arc or within twice the weapon's hit range. Retries wait 0.1 seconds; live targets stay for one second.
4. Rotation uses target lead, the weapon's relative velocity effect and the barrel's speed and arc.
   A non-turret mount can spend its accumulated idle time turning as it acquires a target. A lost target returns the barrel to its mount angle.
5. Projectiles, beams and attached ammunition use the rotating muzzle. `BattleSnapshot.GetBarrels` exposes copied angles and target IDs.
   `BattleRenderer` interpolates turret sprites relative to the interpolated hull.
6. `PilotControls` carries an ally target with selected device bits, plus independent search-request bits.
   `ControlFrame` consumes these requests once. Failed AI tree evaluations still submit them.
   AI fire checks apply the barrel arc only for a matching or null platform target.
7. `ShipDefinition.TargetPriority` supplies initial priority. The entity and `ShipState` carry current priority; AI reads the snapshot.
8. Only the owner searches and consumes pilot target requests. It sends `OwnerOperation.TurretTarget` when a barrel's target changes, including clears.
   Copies retain the received target and calculate rotation locally. They never search, including before predicted shots.
   Incoming records apply at stage 1 when due; late records apply without replaying past ticks.
9. The record names the ship's control index, barrel index, and an optional 64-bit target ID.
   An ID supports allies and targets whose deployment has not arrived. The codec version remains 13, as agreed before release.
   Validation checks sender ownership and the live ship's auto-aiming mount. Application checks them again after pending deployments.
10. `NetworkSession` preserves local ally-target and search requests through input quantization, including requests with unchanged motion and fire controls.
    These requests use the owner's input delay. Remote inputs carry motion and firing; reliable records carry the resulting barrel targets.

`TurretTargetGateTests` is the engine-free two-owner gate scene. It checks held delivery, unchanged-input ally requests,
target clears, duplicate records, and final angle convergence with zero- and five-tick input delays.
The local `Experimental/CombatSimulationHarness` also has a `Turrets` scene with three mounts and six drones per owner.
On 2026-11-07, seven link profiles ran twice at seed 1 and 150 ms corrections: no target mismatches or unexpected failures.
Both state and packet hashes repeated. The asymmetric profile retained its known three-tick pacing offset.

Two hash baselines in `StructureBaselineTests` cover the mounts: a single-player battle and a two-owner duel on `ScriptedBattle.TurretSetup`.
Each side has a hidden 20° barrel, an 80° side turret, a full-circle beam turret, a low-priority target and a redeployment.
Their digest adds barrel angles and targets; the older baselines omit them, so their hashes stay unchanged. A new hash needs owner approval.

## Satellites

Legacy `Satellite` with `SatelliteController` or `AutoAimingSatelliteController`. `SatelliteDefinition`
holds the slot, rest heading, mass, arc limits, velocity and angular factors (legacy 0.75 and 3) and an optional shape.
A `BarrelDefinition` names its carrier: `Hull` or a satellite index. Its position and angle are then in the satellite frame.

1. **Mapping.** `CoreShipMapper` reads each satellite's mount point with the Frontier `SatelliteFactory` formula.
   The slot is the mount point position × (ship scale + satellite scale) / 2. The rest heading
   is the mount point direction plus the platform rotation. The arc is the direction from the ship centre to the mount
   point ± `RotationLimit`; a limit below 5° makes a satellite that does not aim. Main's default mount points
   ((−0.75, ±1.5), direction 0, limit 127) give −10.4°..243.6° on the left: the legacy forward edge, a wider rear edge.
   The mass is cells × `DefaultWeightPerCell` / 1000. The core never derives a left or right slot. The mapper reads
   `IShipInfo.CoreSpecification`, which has every mount point; the legacy simulator keeps mount points 0 and 1.
   A satellite barrel uses the satellite's model scale. Its weapons map as hull weapons; the `satellite weapon` reason is gone.
2. **Kinds.** Legacy `SatelliteFactory` rules. An arc of at least 5° below 360° without an image makes an aiming satellite:
   its one barrel is fixed (arc 0) and the whole satellite turns. Any other satellite keeps the ship heading plus its rest
   heading; an auto-aiming barrel on it turns as a hull barrel, relative to the satellite.
3. **Body.** Each satellite is a physics body without a shape, created at the ship centre and its rest heading when the
   ship gets its pose. Stage 4, after the engines, sets its velocities (legacy `UnitExtensions.MoveTowards`): the ship velocity plus
   the slot offset × 0.75 × w, and the heading error × 3 × w, with w = 1 / (√(1 + mass) − 1) and Unity's angular drag 0.05.
   More than 50 units from its slot, it jumps there. The ship's removal destroys the body.
4. **Shots.** Projectiles, beams and attached ammunition leave from the satellite's present pose and inherit its velocity.
   The satellite takes the recoil. A satellite keeps no spawn history, so a remote copy fires from its present pose.
5. **Aiming satellite.** It searches each tick, as a turret, from its slot. The search arc is centred on its limits:
   centre `rest + (min + max) / 2`, half-width `(max − min) / 2`. Legacy skips this arc test ([behaviour changes](behaviour_changes.md)).
   It turns toward the lead point from the slot when that direction lies inside `rest + min .. rest + max`, else to its rest
   heading. Its target uses the barrel state and `OwnerOperation.TurretTarget`. A weapon's search request or shot only
   updates the weapon values, as legacy `IAimingSystem.Aim`.
6. **AI.** `WeaponMount` reads the muzzle from `BattleSnapshot.GetSatellites`. `AttackTurretTargets` fires an aiming
   satellite's weapon at its target. When the satellite holds the enemy, the fire check compares the aim direction with
   the satellite's muzzle heading, not the ship heading ([behaviour changes](behaviour_changes.md)). Other satellites keep the legacy
   check.
7. **View.** `BattleRenderer` draws each satellite at its interpolated pose in the ship's colour, and a turret on it relative
   to the satellite. A ship's death fades its satellites; a retreat or vanish removes them.
8. **Destructible satellites** (Frontier `DestructibleSatellite`). `SatelliteDefinition` adds
   `HitPoints` and `RespawnTime`; `VelocityFactor` takes Frontier `Steadiness`. A satellite with a shape and at least 1 hit
   point is destructible; any other satellite has no shapes and takes no contacts. The rules:
   1. **Entity.** A destructible satellite is a contact target of its own (`EntityKind.Satellite`, `SatelliteStore`). Its ID
      derives from the ship ID and the satellite index, so both devices know it without a spawn record. It never enters the
      ship store, target searches, roster results or kill counts.
   2. **Contacts.** Projectiles, beams, beam bolts, areas and gravity waves hit it, and a hostile ship rams it. It takes the
      total damage without resistance and the push of a projectile or a gravity wave. It deals no ramming damage. Nothing
      sticks to it. Point defense ignores it. A touch with it ends contact stealth as a touch with a repair bot does.
   3. **Death.** Stage 10 applies the damage; strictly below 0 hit points the satellite dies at stage 12. Its shapes ignore
      everything, its barrels are not ready (`ActiveTick`), and its body keeps following the slot. Hit points become 0.
   4. **Respawn.** At stage 2 of death tick + 1 + `TickTime.AtLeast(RespawnTime)`, before the barrels, the satellite gets
      full hit points and moves to the ship centre and heading (Frontier `FakeRespawn`). Without a respawn time it stays
      destroyed. It leaves with its ship.
   5. **Network.** As a repair bot: the owner keeps the hit points; a remote attacker's contact travels as a hit record; the
      owner's removal record (reason `Death`) destroys the copy at the owner's tick, so both respawn in the same tick. No
      wire format changes. A copy shows full hit points until the record arrives.
   6. **Presentation.** `SatelliteState` adds `IsActive` and `HitPoints`. The `SatelliteChange` event (ship ID, satellite
      index, position) marks a death (`RemovalReason.Death`) or a respawn (`None`). `BattleRenderer` hides a destroyed
      satellite and its turret and plays the drone explosion at its death.
   7. **AI.** A weapon on a destroyed satellite is not ready to fire. `TargetNodes` is unchanged: the AI never targets
      satellites, and the obstacle check skips them as before.

   Mapping: an aiming satellite keeps the legacy velocity factor 0.75, as Frontier's aiming controller does;
   any other satellite takes `Steadiness`. The hit points are `Satellite.HitPoints(ArmorPoints / ArmorMultiplier) ×
   ArmorMultiplier`; `RespawnTime` maps as is. A destructible satellite gets one outline from its sprite's physics shape,
   reduced with tolerance 0.2 (the path with the largest area), or a circle around the sprite bounds. Frontier's
   built-in satellite prefabs have circle colliders instead; Main's prefabs have none, so Main uses the sprite rule for
   every image. Main's built-in satellites have no hit points, so none of them is destructible. `DestructibleSatelliteTests` covers contacts,
   death, respawn, disabled barrels, the snapshot copy, determinism and both network directions.

Examples. `$IronBall` (satellite 24): model scale 1.2, 37 cells, one turret barrel (arc 360, 90°/s). `$Companion_2l` (satellite 4): one fixed barrel at (1, 0).

| # | Situation | Result |
| --- | --- | --- |
| 1 | The ship spawns with `IronBall` | The satellite starts at the ship centre, at its rest heading, and steers to its slot |
| 2 | The ship turns 90° in place | The satellite swings after its slot with inertia; it never collides |
| 3 | The ship warps 44 units | The satellite steers after it; beyond 50 units it jumps |
| 4 | An enemy is behind the ship | The `IronBall` turret turns at 90°/s and fires from the satellite |
| 5 | `Companion_2l` | It fires along the ship heading from the satellite position |
| 6 | The ship dies; the ship retreats | The satellite is destroyed (explosion view); it vanishes |
| 7 | A satellite with a `TargetingUnit` (arc 20, no image) | The whole satellite turns toward targets inside its arc, and keeps its heading for a target outside it |

`SatelliteTests` covers these examples, the arc fix and the remote record. `SatelliteGateTests` is the two-owner gate:
held delivery, ally targets, clears, duplicate records, and converged satellite poses with zero- and five-tick delays.

## Weapon classes and rockets

`CannonDefinition.Mode` copies the legacy weapon classes that fire projectiles from a held key; `Magazine` is the bullet count (multi-shot) or the burst length (machine gun). Examples: [Weapon class examples](#weapon-class-examples).

1. **Multi-shot** (legacy `MultishotCannon`). One shot needs the cooldown, the barrel and `Magazine × cost` of energy, spent at once. It requests `Magazine` bullets from one spawn slot in one tick (sequences 0 to n − 1), each with its own spread draw and recoil. One barrel shot.
2. **Machine gun** (legacy `MachineGun`). While the key is held, the magazine is not empty, the cooldown is over and the energy is above the cost (a strict check), the gun fires one bullet whenever the barrel is ready (every 3 ticks). After the last shot, the next update without a shot refills the magazine and starts the cooldown. A released key keeps the count. A confirmed shot re-syncs only the barrel, because the weapon cooldown follows bursts; the copy window of a shot is the barrel cooldown.
3. **Random factor.** Legacy `WeaponFactory` sets `RandomFactor` 0.2 (machine gun) and 0.3 (multi-shot): each bullet's speed and lifetime vary by (r − 0.5) × factor. `BattleWorld.DrawShot` draws them from `CounterRandom` (`ShotVariation`, the bullet ID): speed, then lifetime. A copy that adopts the owner's ID takes the owner's draws. Homing thrust and the speed cap scale with the speed; the turn rate does not (legacy).
4. **Rocket** (legacy `RocketController`, `BulletDefinition.IsRocket`). From the tick after its spawn tick, stage 4 changes the velocity by `normalize(max(forward speed, speed) × heading − v) × speed / (0.1 + inertia) × dt`. It also removes the sideways speed. The thrust keeps full size until the velocity matches: the forward speed ends up to one tick of thrust above the speed, and a sideways remainder flips sign each tick (legacy). It never turns. A rocket on an attached bullet does nothing, so the mapper maps it as a plain bullet.
5. **Late spawns.** A late spawn record applies at stage 1, before stage 4. `RocketSteering.Advance` moves a late projectile from its spawn tick to the start of the present tick, with the thrust of the ticks between; a plain projectile moves on a line. A shot copy, a confirmed launch and a late child use it, so a remote rocket matches its owner without corrections.
6. **Mapper.** `CoreWeaponMapper` maps `MultiShot` and `MashineGun` weapons to cannons with the mode and `Magazine`; a magazine below 1 is inert (`weapon class … without magazine`). `Rocket` controllers take `StartingVelocityModifier`. `Manageable` weapons map to the manageable mode; `StickyMine` controllers set `StickyLifetime` (inert: `sticky bullet attached to the parent`, `sticky bullet without lifetime`).
7. **Manageable** (legacy `ManageableCannon`). A shot needs the key, the cooldown, the barrel and the energy, as a cannon; it records no barrel shot. Stage 5 hands the bullet to the device (`CannonDevice.Hold`), and the device state names it (`DeviceState.ActiveBullet`). While the bullet flies, the device is active and ready while the key is held, whatever the barrel and the energy; a released key makes the owner mark the bullet's detonation at stage 2 (`BulletStore.MarkDetonation`). Legacy also needs a ready barrel, so another weapon's shot on that barrel detonated the bullet; the core fixes this defect ([behaviour changes](behaviour_changes.md)). A retreat counts as a released key. The update that finds the bullet gone records the barrel shot and starts the weapon cooldown; it fires nothing. A dead ship's bullet flies on, and nobody detonates it.
8. **Detonation** (legacy `Bullet.Detonate`). A bullet marked before the physics step takes no contacts in that tick and is no target. Stage 12 removes it with `Death` and runs `Destroyed`, then `Detonated` whatever `DetonateWhenDestroyed` (`BulletEntity.Detonates`). The children start at the bullet's pose after that tick's move: one tick of flight later than legacy.
9. **Sticky mine** (legacy `StickyController`, `StickyMine`). Stage 8 records the first ship, drone or tail segment a sticky bullet touches. At the next stage 4 the bullet rides on that body (physics `AttachBullet`) at its pose in the body frame, with the offset × 0.9. Its expiry moves by `StickyTicks`, and the owner detonates it at stage 4 of the tick `StickyTicks − 1` after the stick tick. When the target leaves, the bullet leaves at the next stage 12 with `Disposal` and no triggers. Physics never hits an attached bullet's parent, but legacy keeps the stuck bullet inside its target's collider: each step, `BulletStore.CollectStuckHits` adds one time-0 overlap contact of a stuck `OverTime` bullet on its target's first shape, so its damage over time goes on.
10. **Network.** Only the owner detonates and sticks. A copy takes the weapon cooldown from the owner's removal record: the tick after the record's tick, however late it arrives (`CannonDevice.OnRemoteRemoval`); a confirmed shot of a manageable cannon re-syncs neither cooldown nor barrel. The owner sends a stick as a `MissileTarget` record; the copy sticks to that target at its own pose when the record applies. A stick to a tail segment sets the record's segment flag (`SessionCodec` version 11): the segment travels as its entity ID.
11. **Charging** (legacy `ChargeableCannon`; `CannonDefinition.Charged`, mode `Charging`, and `BeamDefinition.Charged`). `WeaponCharge` holds the rule for both devices. A held key starts the charge when the barrel is ready and the energy is at least half the full cost; the start spends nothing and counts charge tick 1. Each later tick with the key held spends `EnergyCost × 0.02 / ChargeTime` and adds a tick; from `TickTime.After(ChargeTime)` ticks on, the key holds the charge for free. The charge c is the ticks over `ChargeTime × 50`, 1 from `TickTime.AtLeast(ChargeTime)` ticks. A released key, a blocked bit, a retreat or energy that runs out fires the charge at that tick when it has at least 6 ticks (more than 0.1 s), else drops it with its energy. The shot records a barrel shot; there is no weapon cooldown. `DeviceState.Charge` shows c, `Ready` is legacy `CanBeActivated` (a running charge, or the barrel and half the cost), `Cooldown` is the barrel only, and `ActiveBullet` is the last shot's bullet while it lives. A charging weapon is not a shot weapon: a warp lets it charge and fire.
12. **Charged definitions.** The shot uses `BulletDefinition.WithCharge(c)` or `BeamDefinition.WithCharge(c)`, cached per device and charge tick count (`CannonDevice.BulletFor`, `BeamDevice.BeamFor`); a full charge is the device's own definition. Legacy `BulletStats` with `PowerLevel` c: damage, push and radial push × c; range × c, or 0 at c ≤ 0.1 (a beam then hits nothing; a bullet without a body lifetime expires after its first step); body size, collider radius, inertia, momentum, recoil and beam-bolt length × (0.5 + 0.5c). A body lifetime stays, except a charged beam's (× (0.5 + 0.5c); [behaviour changes](behaviour_changes.md)). Each child bullet takes its parent's charge, recursively (behaviour change "Charged child bullets"; legacy keeps the charge of the weapon's first shot). `Uncharged` and `Charge` name the source; the scene looks up the view by `Uncharged` and scales its size.
13. **Charge network.** The owner's spawn record carries the shot's charge ticks (`OwnerOperation.ChargeTicks`). The receiver builds the bullet or beam of that charge; a copy that its own control frames fired takes the owner's definition and expiry (`TakeCharge`), but its body keeps the radius of its predicted charge. A confirmed shot ends the copy's own charge that started at or before the shot (`WeaponCharge.EndAt`), so a missed release frame fires no second shot. The copy window of a charging weapon is the barrel cooldown plus 6 ticks, minus 1. Corrections carry no charge.
14. **Charging mapper and AI.** `RequiredCharging` with a beam controller maps to a charged beam (the shot-beam limits of [Beams](#beams), item 12), any other controller to a charging cannon; the fire-rate cooldown is the charge time. A fire rate of 0 or below is inert (`charging weapon without fire rate`). AI: `IsReadyToFire` needs c = 1; `Activate` releases the key; `SustainAim` tracks a charging weapon while its `ActiveBullet` lives; `ChargeWeaponsNode` (legacy `ChargeWeaponsNode`) holds the key of each charging weapon whose remaining cost `EnergyCost × (1 − c)` the free energy covers, or while the energy is at least 99%, and reserves that cost; Running while one charges, Success when all held ones are charged. `ChargeTests` covers rows 1-9 and 11 of [Weapon class examples](#weapon-class-examples), the definitions and three network cases.
15. **Continuous cannon** (legacy `ContinuousCannon` with a bullet that is not a beam; mode `Continuous`). The device holds one bullet, as a manageable cannon does. A shot needs the key, the weapon cooldown and a ready barrel, and costs `EnergyCost` (legacy `ActivationCost`: `AuraEmitter` is no continuous controller, so no × lifetime). While the bullet lives, each tick with the key and the cooldown over pays `EnergyCost × 0.02` and renews its lifetime from that tick (`Auras.Renew`, legacy `Lifetime.Restore`); any other tick, also one without the energy, restarts the cooldown (legacy `TimeFromLastUse = 0`). The update that finds the bullet gone may fire the next one. `Ready` needs the cooldown, and the barrel only without a bullet; no energy check. A retreat counts as a released key; a warp does not block it.
16. **Aura** (legacy `AuraController`, `BulletDefinition.IsAura`). `Radius` is the full radius. At the end of stage 5 the aura grows one tick, to at most `AuraGrowthTicks` (the body lifetime in ticks), and never above the ticks of lifetime left before this tick's step: g = min(g + 1, G, G − (tick − renewal tick)). Physics takes the radius R × g / G (`PhysicsWorld.SetBulletCircle`; the local center scales with the radius). At g = 0, the last tick of its lifetime, it takes no contacts. So a held aura grows in G ticks and stays; a released one shrinks to 0 over its lifetime; one released during growth grows until it meets the falling share. The snapshot shows g / G (`BulletState.AuraPower`); the scene scales the area sprite by it. The mapper maps `AuraEmitter` on any weapon (inert: `aura without lifetime`) at legacy full size 2 × `BodySize`, and a `Continuous` weapon with it to a continuous cannon.
17. **Aura network.** Only the owner expires an aura: its weapon's renewals follow the owner's keys. A copy grows and shrinks its aura by the control frames it has and leaves it with the owner's removal record (`BulletStore.MarkDeaths`); a late record adds the aura whatever its spawn tick. A copy adopts its device's held aura at any spawn tick, as a continuous beam; a record of another aura removes the held one, a prediction. No codec change. `AuraTests` covers rows 1-4 of [Weapon class examples](#weapon-class-examples), a renewal while the aura shrinks, damage while it grows and shrinks, and the network rule.

### Weapon class examples

Times are in ticks of 0.02 s. T is the tick of the shot or of the key press with the barrel ready. Warp row 4 is the
WarpDrive table of [Device examples](core_devices.md#device-examples).

**Multi-shot and machine gun** (`WeaponClassTests`). `PulseMultiCannon_M_1`: magazine 7, fire rate 3 (cooldown 17
ticks), 0.7 energy per bullet, spread 50°. `PulseMashineGun_M_1`: magazine 20, fire rate 0.5 (cooldown 100 ticks), 1
energy per shot. Barrel cooldown: 3 ticks.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Multi-shot: key held at T, energy 10 | 7 bullets at T, each with its own random direction within ±25°. Energy −4.9 in one step. One barrel shot. Recoil from each bullet. Next volley at T + 17 |
| 2 | Multi-shot: energy 4 | No shot; nothing is spent (the check is for the full volley) |
| 3 | Machine gun: key held from T | Shots at T, T + 3, …, T + 57 (20 shots). At T + 58 the magazine refills and the 100-tick cooldown starts: next burst at T + 158 |
| 4 | Machine gun: key released after 11 shots | The magazine keeps its count. The next press fires the last 9 shots, then the cooldown starts (legacy) |
| 5 | Machine gun: energy 1 | No shot: legacy needs energy above the cost |
| 6 | During a warp | Both are blocked: they are shot weapons (warp row 4) |

`RocketLauncher_M_1` (`Rocket` controller): speed 30, inertia 0.05, so the acceleration is 30 / (0.1 + 0.05) = 200 u/s².
The bullet starts at 0.1 × 30 = 3 u/s along its heading, plus the ship velocity, and reaches 30 u/s in about 7 ticks. It
removes its sideways speed at the same rate. It never turns.

**Manageable** (`ManageableTests`). `FragBomb_M_1`: fire rate 0.3 (cooldown 167 ticks), energy 25, speed 6, range 50;
20 fragments on `Detonated` and on `Expired`.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Key pressed at T, energy 30 | The bomb fires; energy 5 |
| 2 | Key held; released at T + 50 | The bomb detonates at T + 50: `Detonated` triggers (20 fragments) |
| 3 | Key held; the bomb hits or expires at T + 80 | The weapon sees the loss at T + 81: the barrel and the 167-tick cooldown start there |
| 4 | Key pressed again while the bomb flies | No new shot until the bomb is gone |
| 5 | Pressed at T, released at T + 1 | The bomb detonates at T + 1, near the barrel |
| 6 | The ship dies while the bomb flies | The bomb flies on until it hits or expires; nobody can detonate it. A bullet attached to its ship leaves with it ([behaviour changes](behaviour_changes.md) row "Attached bullet after its ship") |
| 7 | AI | `TrackControllableAmmo` holds the key while the bomb closes on its target (closing speed ≥ −0.1 u/s), else releases it. Trees without the node (`Ship.Idle`, `Dummy`, `PointDefenseDrone`, `StarbasePassive`) detonate the bomb one tick after the shot, as legacy does |

**Charging** (`ChargeTests`). `ChargedLaser_M_1`: fire rate 0.2, so a full charge takes 5 s (250 ticks); energy 50 for
a full charge (0.2 per tick); beam range 25, lifetime 1 s, 200 heat per second, size 1. The charge c is the charge
ticks / 250, at most 1.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Key pressed at T, energy ≥ 25, barrel ready | The charge starts. Nothing is spent at T (legacy) |
| 2 | Key held | Each later tick spends 0.2 energy and adds one charge tick. Full charge at T + 249; T + 250 still pays, so a full charge costs 50. From T + 251 the key holds the charge without cost |
| 3 | Released at T + 125 (c = 0.5) | The beam fires at the release tick: damage × c (100 per second), push × c, range × c (12.5), size × (0.5 + 0.5c) (0.75), lifetime × (0.5 + 0.5c) (0.75 s; [behaviour changes](behaviour_changes.md) row "Charged beam lifetime") |
| 4 | Released at 5 charge ticks or fewer (0.1 s) | No shot; the spent energy is lost |
| 5 | Energy runs out while charging | The weapon fires at once with its charge, as on a release |
| 6 | c ≤ 0.1 (`ChargedLaser_L_1`: 10 s full charge, released after 0.5 s) | Range 0: the beam hits nothing (legacy) |
| 7 | After the shot | Only the barrel cooldown (3 ticks). The device state shows the charge (0 to 1); `Cooldown` is the barrel only |
| 8 | During a warp | Charging is allowed (warp row 4) |
| 9 | `AntiMatterBomb_L_1` | The attached carrier spawns its explosion at creation. The explosion takes the carrier's charge: damage, push and radius as row 3 ([behaviour changes](behaviour_changes.md) row "Charged child bullets"). Lifetimes stay fixed |
| 10 | AI | `IsReadyToFire` is false below full charge. `Activate` releases the key, so the weapon fires. `ChargeWeapons` holds the keys, reserves the energy still needed (cost × (1 − c)) and returns `Running` while any weapon charges |
| 11 | Retreat during a charge | The retreat releases the key, so the weapon fires its charge (legacy `ShipRetreatEffect`) |

**Aura** (`AuraTests`). `Pulsar_M_2`: continuous, no cooldown, 8 energy to start and 8 per second, size 7, lifetime 2 s,
25 damage per second over time, attached to the ship.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Key held | The aura spawns at scale 0 and grows to full size in 2 s. It costs 8 energy per second |
| 2 | Released at full size | The lifetime runs: the aura shrinks to 0 in 2 s and still deals damage |
| 3 | Released during growth | It grows until its size meets the falling lifetime share, then shrinks with it |
| 4 | Energy runs out | As a release |

## Beams

Immediate shutdown replaces the legacy lifetime tail ([behaviour changes](behaviour_changes.md)).

1. **Definition.** `BeamDefinition` is a device with barrel index, cooldown seconds, activation cost, energy per second, range and damage per second. Values must be finite; range is positive and costs, cooldown and damage are nonnegative. A beam has no recoil; items 10 and 11 give its spread and tracking.
2. **Activation.** Stage 2 checks the held bit, weapon cooldown, shared barrel cooldown and activation payment. The first active tick pays only activation energy. Later ticks pay `EnergyPerSecond × 0.02` after resource recharge. Each successful tick deals `DamagePerSecond × 0.02`. Failed payment spends nothing and gives no partial damage. A cost of 0 always passes ([Ship resources](core.md#ship-resources)).
3. **Shutdown.** Release, failed payment or retreat start stops the ray before stage 6 and starts cooldown on that tick. A held bit can restart after cooldown and energy recovery, but never on the shutdown tick. A beam records one barrel shot on activation; maintaining it does not occupy the barrel.
4. **Lifetime and identity.** Stage 5 creates one entity in `BulletStore` using the normal child ID. It has no physics body or collider, cannot be hit, and has no projectile expiry. The same ID lasts through the activation. Stage 12 removes stopped beams with `Disposal`. Parent removal marks attached beams before releasing parent state; projectiles still outlive their parent.
5. **Queries.** Stage 6 samples the current muzzle pose and performs one pass-through ray cast with eight reusable hit slots. It uses the energy collision filter and ignores the parent body. Enemy ships and missiles block the beam; friendly ships, friendly missiles and energy bolts do not. The ray and its no-hit endpoint use the physics limit of the smaller arena dimension. The snapshot draws the beam from the muzzle after the physics step, so it stays on the barrel that the snapshot shows (`BeamQueries.Drawn`). A hit keeps its point; a ray without a hit moves its endpoint with the muzzle. Hits and damage use the ray as cast.
6. **Selection.** Stage 8 collects the retained ray candidates; stage 9 selects the nearest valid target after disarms. A hit consumes this tick's ray, not the beam entity. Shield priority breaks equal-distance ties before entity ID and shape order. Damage-over-time deduplication limits each attacker/target pair to one hit per tick.
7. **Overflow.** If all eight returned targets are invalid and physics reports overflow, that tick has no hit. `BeamQueries.ExhaustedRayCount` increments and a warning identifies the battle, tick and beam. Overflow with an accepted target does not increment it.
8. **Validation.** `BeamTests` covers legacy LaserBeam_S_1 values, energy boundaries, cooldowns, retreat, identity, query ordering, shields, missiles, wrapping, snapshots and exhausted buffers. `PointDefenseTests` also checks real disarms through complete battle steps, including exhausted ray buffers. Sustained hits and repeated activations allocate zero bytes after warm-up.
9. **Shot beam** (legacy `CommonCannon` with a beam controller). `BeamDefinition.Shot` has a lifetime (`IsShot`); `ActivationCost` is the energy per shot and `EnergyPerSecond` is 0. The device fires as a single-mode cannon: the held bit, the weapon cooldown from the last shot, the barrel and the energy, then one barrel shot. It holds no beam (`DeviceState.ActiveBullet` is empty) and is a shot weapon, so a warp blocks it. The beam rides on its barrel and expires after `LifetimeTicks` (`TickTime.After`) at stage 11, as a projectile does; stage 12 removes it with `Expiry`. Ship removal removes a live shot beam with `Disposal`, without triggers (legacy `BulletCompositeDisposable`).
10. **Spread** (legacy `BeamController`). Each tick stage 6 turns the ray from the barrel by (r − 0.5) × `Spread`, for a continuous or a shot beam. `r` comes from `CounterRandom` (`BeamJitter`, the beam ID and tick), so a remote copy with the owner's ID draws the same angle. A beam without spread draws nothing.
11. **Tracking** (legacy `LookAtTargetController`, `TrackingAngle` > 0). Stage 6 points the ray at the position of the target the beam touched in the previous tick (a ship, a tail segment or a missile; the nearest torus image), at most `TrackingAngle` from the barrel. Without a target it turns by (2r − 1) × `Spread`: the full spread either way (legacy).
12. **Mapper.** A `Common` weapon with a beam controller maps to a shot beam with `Body.Lifetime` (inert: `shot beam without lifetime`); `RequiredCharging` maps to a charged beam ([Weapon classes and rockets](#weapon-classes-and-rockets), item 11); other classes that fire projectiles keep the reason `cannon with controller Beam`. Both forms take the weapon `Spread`, the controller `TrackingAngle`, the whole payload ([Impact payload](#impact-payload)) and `Scale`, and the same limits: a positive range and `AttachedToParent` (inert: `beam not attached to the parent`; legacy leaves such a beam at its spawn pose). The mapper drops `RestoreLifetime` with a warning ([Impact payload](#impact-payload)). Every form takes spawn, `Detonate` and field triggers on every condition ([Bullet triggers](#bullet-triggers), item 9). A charged beam also needs damage over time. A Common shot beam also allows `HitAllTargets`.
13. **Beam bolt** (legacy `MovingBeamController` and `RayCastCollider`). A cannon bullet with `BeamLength` > 0 is a ray of up to that length from its pose along its heading (`BeamBolts`). Its physics body pairs with nothing, and point defense skips it (the legacy prefab has no collider). It launches with `ParentVelocityEffect` × the ship velocity only. Its ray is 0 in the spawn tick, then speed × age × 0.02, at most the length and the range. In the tick the ray reaches the length (`GrowthTicks`, `TickTime.AtLeast(length / speed)`), stage 4 adds speed × heading to its velocity. Its lifetime starts after the growth, so `LifetimeTicks` and the random-factor draws add the growth ticks. In flight the ray is the remaining lifetime × speed when that is shorter than the length; otherwise the length, capped by the range (the legacy collider keeps its growth cap). A late spawn record replays the launch in `RocketSteering.Advance`.
14. **Bolt contacts.** Stage 6 casts the ray on the poses at the start of the step, with the energy filter, ignoring the bolt's ship. Each hit becomes a projectile contact (`BulletSweep`, time 0, the ray fraction orders the targets), so the projectile rules apply: a `FirstTarget` bolt stops at its first valid hit and runs its `Hit` triggers; an `AllTargets` bolt hits a unit when the unit enters its ray (it was not on the ray in the tick before); an `OverTime` bolt hits every tick. Only missiles among bullets take its hits. A ray without pass-through (`Piercing` false: every beam shape but `PiercingLaser`) gives an `AllTargets` or `OverTime` bolt its first unit only. Stage 9 cuts such a ray at its first accepted hit for the view: the snapshot draws it from the bolt's pose after the step (`BulletState.HasRay`, `BeamEndPoint`), 0 once the bolt has passed the hit. The network needs no new record: a bolt is a plain projectile (spawn record with its launch pose).
15. **Bolt mapper.** A beam shape on a cannon with the `Projectile` or `Parametric` controller maps to a beam bolt; its length is `Body.Length`, or the body size when 0 (a child scales it by `AoeRadiusMultiplier`). Inert: `beam bolt with controller …`, `beam bolt with hit points`, `beam bolt attached to the parent`, `beam bolt without speed` (not for `Parametric`: [Parametric bullets](#parametric-bullets)). `BeamBoltTests` covers growth, launch, lifetime, shrink, the range cap, first-hit and piercing rays, damage over time, point defense and a late remote copy.

### Beam examples

Times are in ticks of 0.02 s. Warp row 4 is the WarpDrive table of [Device examples](core_devices.md#device-examples).

**Shot beams and tracking** (`ShotBeamTests`). `LaserCannon_M_1`: `Common`, fire rate 8 (cooldown 7 ticks), energy 1
per shot, range 10, lifetime 0.1 s (6 ticks), 20 heat per second over time, attached to the barrel.
`LightningCannon_S_3`: spread 60°.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Key held | A new beam every 7 ticks. Each beam lives 6 ticks, turns with the ship and deals damage over time while it touches. The device does not hold it: the beam ends by its lifetime |
| 2 | Spread | Each tick the beam points at the barrel angle plus a random angle within ±half the spread (±30° for `LightningCannon_S_3`). Random: counter-based (purpose `BeamJitter`), so the copy computes the same angle |
| 3 | During a warp | Blocked: a shot beam is a `Common` weapon (warp row 4) |
| 4 | Tracking (`EnergyBeam_M`, 60°) | While the beam touches a target, each tick it points at the target centre, at most 60° from the barrel angle. Without a touched target it points along the barrel, plus a random angle within ±the spread (full spread, legacy) |

**Beam bolts** (`BeamBoltTests`). `IonCannon_M_1`: speed 100, range 40, length 6, hits the first target.

| # | Situation | Result |
| --- | --- | --- |
| 1 | Spawn tick | The bolt is a ray from the barrel. It moves with the ship velocity (× `ParentVelocityEffect`), not with its own speed |
| 2 | Growth | The ray grows by 2 u per tick (100 u/s) until it is 6 u long (3 ticks). Its lifetime does not run during the growth |
| 3 | Flight | Then the bolt moves at 100 u/s along its heading with a 6 u ray. In its last 0.06 s the ray shrinks to the remaining lifetime × speed |
| 4 | Hit | The first body along the ray takes the hit, and the bolt dies (`HitFirstTarget`) |
| 5 | Pass-through (`HeavyPlasmaEmitter`, `PiercingLaser`) | Every body takes one hit when it enters the ray; the bolt flies on ([behaviour changes](behaviour_changes.md) row "Piercing bolt hits") |
| 6 | Length above range (`ChargedLaser_L_2`: length 100, range 80) | The ray stops growing at the range, and its lifetime still does not run until the length is reached (legacy) |
