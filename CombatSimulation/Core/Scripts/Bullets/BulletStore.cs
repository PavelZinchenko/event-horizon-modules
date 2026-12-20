using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // One projectile or beam in the struct store. Only projectiles have a physics bullet.
    internal struct BulletEntity
    {
        public int Generation;
        public bool IsAlive;

        public EntityId Id;
        // The direct parent: a ship, or a bullet for a child bullet.
        public EntityId ParentId;
        // The ship that fired the bullet or its first ancestor. Allegiance changes follow it.
        public EntityId ShipId;
        // Capture keeps spawn identity and source weapon, but changes whose allegiance the missile follows.
        public EntityId? AllegianceOwner;
        public EntityId SourceShipId => AllegianceOwner ?? ShipId;
        // The unit that gets the bullet's performance credit (ShipEntity.CreditUnit of ShipId); it outlives the ship.
        public Unit SourceUnit;
        public int Side;
        public Allegiance Allegiance;
        public int Owner;
        // The weapon of ShipId, for children too: hits name it.
        public int DeviceIndex;
        public BulletDefinition Definition;
        public BulletId Body;

        // Legacy RandomFactor of a child bullet: the share of the definition's speed and thrust (1 otherwise).
        public float SpeedScale;
        public float Speed => Definition.Speed * SpeedScale;
        public float Acceleration => Definition.Acceleration * SpeedScale;

        // Owner only: contacts of this tick whose Hit triggers stage 12 runs.
        public int PendingHits;
        // The tick each trigger with a cooldown is ready again (legacy ActionWithCooldown); 0 is ready. The store keeps
        // the array with the slot, so it can be longer than Triggers.
        public long[] TriggerReadyTicks;
        // Owner only: the Hit runs of each field trigger (PullFields). The store keeps the array with the slot.
        public int[] FieldHits;
        // An AllTargets beam: the bodies this shot has hit. The store keeps the set with the slot.
        public HashSet<EntityId> BeamHitTargets;
        public IReadOnlyList<BulletTriggerDefinition> Triggers => IsBeam ? BeamDefinition.Triggers : Definition.Triggers;
        public BulletTriggerConditions TriggerConditions =>
            IsBeam ? BeamDefinition.TriggerConditions : Definition.TriggerConditions;
        public bool DetonateWhenDestroyed => IsBeam ? BeamDefinition.DetonateWhenDestroyed : Definition.DetonateWhenDestroyed;

        // The children spawned for one spawn tick, across triggers: the sequence of the next child's identity.
        public long ChildTick;
        public uint ChildCount;

        // Exactly one definition is set. Beams keep the ray pose sampled at stage 6.
        public BeamDefinition BeamDefinition;
        public bool IsBeam => BeamDefinition != null;
        public Vec2 BeamOrigin;
        public float BeamAngle;
        public Vec2 BeamEndPoint;
        public bool RayOverflow;

        // A beam's progressive ramp: the first body on the ray and the tick its contact started.
        public EntityId RampTargetId;
        public long RampTick;

        // The progressive ramp of a bullet over time: each target's contact (RampContact). The store keeps the map
        // with the slot.
        public Dictionary<EntityId, RampContact> Ramps;

        // A beam bolt's ray length in this tick: cast at stage 6, cut at its first hit at stage 9.
        public float RayLength;

        // The last tick the bullet flies in; stage 11 of that tick marks its expiry.
        public long ExpiryTick;

        // A damage zone (Definition.IsZone): its ZoneSetup.Tag.
        public long ZoneTag;

        // A restoring bullet on its owner: its full lifetime in ticks, which caps the restore, and the fraction of a
        // tick restored but not yet added to the expiry.
        public int LifetimeCapTicks;
        public float RestoreCarry;

        // An aura: the tick its lifetime last started (its spawn, or its weapon's renewal), and its size in ticks of
        // growth (Auras).
        public long RenewTick;
        public int AuraTicks;
        public float WaveScale;
        public float FlightLifetime;

        // A Parametric bullet (ParametricMotion): its anchor (world, or local to its carrier when attached), set from
        // its anchor tick; the last finite formula values; whether its size gives no contacts; and the size factor the
        // view and the falloff read (0 while hidden, negative when mirrored).
        public bool Anchored;
        public Vec2 AnchorPosition;
        public float AnchorAngle;
        public Vec2 PathOffset;
        public float PathAngle;
        public float PathSize;
        public float PathLength;
        public bool PathHidden;
        public float SizeFactor;

        // Legacy Body.WorldScale: the definition's, times the size of a Parametric bullet.
        public float Scale => Definition.IsParametric ? Definition.Scale * Math.Abs(SizeFactor) : Definition.Scale;
        public float Falloff(float distance, float targetScale) => Definition.Falloff(distance, targetScale, Scale);

        // A missile: its hit points, and the damage accepted at stage 9 that stage 10 applies.
        public float HitPoints;
        public float PendingDamage;

        // Homing target, the beam's selected ray target, or a sticky bullet's target (null without one).
        public EntityId TargetId;
        // Homing only: the tick of the next scheduled search.
        public long NextSearchTick;

        // Set at stage 9 (stopped at a hit) or stage 11 (expired); stage 12 applies it.
        public RemovalReason PendingRemoval;

        // An attached bullet that leaves with its ship runs no triggers.
        public bool SkipTriggers;

        // Legacy Bullet.Detonate: a Death that runs the Detonated triggers whatever DetonateWhenDestroyed.
        public bool Detonates;

        // A sticky bullet rides on its TargetId's body; the owner detonates it at stage 4 of DetonationTick.
        public bool Stuck;
        public JointId HarpoonRope;
        public long DetonationTick;

        // The owner's spawn tick. A remote bullet is Confirmed once its owner's fire record arrives; local bullets
        // are confirmed at creation.
        public long SpawnTick;
        public bool Confirmed;

        // Homing projectiles in a network battle. On the owner: the batch tick of the last correction sent. On a remote
        // copy: the tick of the last correction applied, and one held for stage 1.
        public bool Corrected;
        public long CorrectedTick;
        public bool HasCorrection;
        public long CorrectionTick;
        public MissileCorrection Correction;
    }

    // A target's contact with a bullet over time: its first tick and its last tick.
    internal struct RampContact
    {
        public long Start;
        public long Last;
    }

    // Bullets in a struct array with a LIFO free list (about 2,000 at R2). Allocation order never affects public IDs.
    internal sealed class BulletStore
    {
        public int AliveCount { get; private set; }

        // Upper bound of the indices; iterate with IsAlive.
        public int Capacity => _count;

        public ref BulletEntity this[int index] => ref _items[index];

        public bool IsAlive(int index) => _items[index].IsAlive;

        public EntityHandle GetHandle(int index) => new EntityHandle(EntityKind.Bullet, index, _items[index].Generation);

        public int Allocate()
        {
            int index;
            if (_freeCount > 0)
            {
                index = _free[--_freeCount];
            }
            else
            {
                // The free list grows with the store, so a tick that frees many bullets late allocates nothing.
                if (_count == _items.Length)
                {
                    Array.Resize(ref _items, _items.Length * 2);
                    Array.Resize(ref _free, _items.Length);
                }
                index = _count++;
            }

            ref var bullet = ref _items[index];
            Reset(ref bullet, bullet.Generation + 1);
            bullet.IsAlive = true;
            ++AliveCount;
            return index;
        }

        public void Release(int index)
        {
            ref var bullet = ref _items[index];
            Reset(ref bullet, bullet.Generation);

            _free[_freeCount++] = index;
            --AliveCount;
        }

        // Clears the slot but keeps its trigger timers, field hits and hit set, so a reused slot allocates nothing.
        private static void Reset(ref BulletEntity bullet, int generation)
        {
            var readyTicks = bullet.TriggerReadyTicks;
            var fieldHits = bullet.FieldHits;
            var hitTargets = bullet.BeamHitTargets;
            var ramps = bullet.Ramps;
            if (readyTicks != null) Array.Clear(readyTicks, 0, readyTicks.Length);
            if (fieldHits != null) Array.Clear(fieldHits, 0, fieldHits.Length);
            hitTargets?.Clear();
            ramps?.Clear();
            bullet = default;
            bullet.Generation = generation;
            bullet.TriggerReadyTicks = readyTicks;
            bullet.FieldHits = fieldHits;
            bullet.BeamHitTargets = hitTargets;
            bullet.Ramps = ramps;
        }

        // False for a stale or foreign handle.
        public bool TryGet(EntityHandle handle, out int index)
        {
            index = handle.Index;
            return handle.Kind == EntityKind.Bullet && index >= 0 && index < _count && _items[index].IsAlive &&
                   _items[index].Generation == handle.Generation;
        }

        // Links the physics bullet, so that a physics hit resolves to the store entry.
        public void SetBody(int index, BulletId body)
        {
            _items[index].Body = body;
            if (body.Index >= _byBody.Length) Array.Resize(ref _byBody, Math.Max(body.Index + 1, _byBody.Length * 2));
            _byBody[body.Index] = index;
        }

        public bool TryGetByBody(BulletId body, out int index)
        {
            index = body.Index >= 0 && body.Index < _byBody.Length ? _byBody[body.Index] : -1;
            return index >= 0 && _items[index].IsAlive && !_items[index].IsBeam && _items[index].Body.Equals(body);
        }

        // Stage 9. A non-bullet handle is ignored. The first reason wins.
        public void MarkRemoval(EntityHandle handle, RemovalReason reason)
        {
            if (TryGet(handle, out var index) && _items[index].PendingRemoval == RemovalReason.None)
                _items[index].PendingRemoval = reason;
        }

        // Owner only, before the physics step: a manageable weapon's released key (stage 2) or a sticky bullet's timer
        // (stage 4). Legacy Bullet.Detonate destroys the bullet at once, so it takes no contacts in this tick; stage 12
        // runs its Destroyed and Detonated triggers and removes it.
        public void MarkDetonation(int index)
        {
            ref var bullet = ref _items[index];
            if (bullet.PendingRemoval != RemovalReason.None) return;
            bullet.PendingRemoval = RemovalReason.Death;
            bullet.Detonates = true;
        }

        // Stage 8. Each physics hit on a live ship or missile becomes a candidate. Every physics bullet is
        // pass-through, so physics reports the first hit on each target unit; the resolver keeps the first valid one
        // (contact ordering). An AllTargets bullet takes a unit only when it enters (physics Begin); an OverTime bullet
        // takes every touching unit, with one tick of its damage. Neither stops at a hit. A bullet marked for removal
        // before the step (a detonation) takes no contacts and is no target; a sticky bullet records the first ship,
        // drone, tail segment or asteroid it touches.
        public void CollectHits(long tick, PhysicsWorld world, ShapeTable shapes, ShipStore ships, TailSegmentStore segments,
            ContactResolver resolver, RepairBots bots = null, Asteroids asteroids = null, SatelliteStore satellites = null)
        {
            var hits = world.BulletHits;
            for (var i = 0; i < hits.Length; ++i)
            {
                ref readonly var hit = ref hits[i];
                if (!TryGetByBody(hit.Bullet, out var index)) continue;
                ref readonly var bullet = ref _items[index];
                if (bullet.PendingRemoval != RemovalReason.None) continue;
                var definition = bullet.Definition;
                // An aura of size 0 (the last tick of its lifetime) touches nothing.
                if (definition.IsAura && bullet.AuraTicks == 0) continue;
                if (definition.Impact == BulletImpact.AllTargets && !hit.Begin) continue;

                var candidate = new ContactCandidate
                {
                    Time = hit.Fraction,
                    Kind = ContactKind.Hit,
                    Attacker = bullet.Id,
                    Source = ContactSource.BulletSweep,
                    AttackerHandle = GetHandle(index),

                    // A bolt and a missile both stop at their first valid contact.
                    AttackerPassThrough = definition.Impact != BulletImpact.FirstTarget,
                    // One hit per target entity and step, whatever its units.
                    OncePerTargetEntity = definition.Impact != BulletImpact.FirstTarget,
                    DamageType = definition.Payload.PrimaryDamageType,
                    Point = hit.Point,
                };

                Allegiance targetAllegiance;
                Vec2 targetPosition;
                float targetScale;
                var devouredHitPoints = 0f;
                if (hit.Target.IsBullet)
                {
                    // Legacy: only a missile takes damage from a bullet (MissileDamageHandler), and a missile does not
                    // detonate on an energy bolt (DetonateAtTargetAction). A missile flies through bolts unharmed.
                    if (!TryGetByBody(hit.Target.Bullet, out var targetIndex)) continue;
                    ref readonly var targetBullet = ref _items[targetIndex];
                    if (!targetBullet.Definition.IsMissile || targetBullet.PendingRemoval != RemovalReason.None) continue;

                    if (definition.FriendlyFire && !bullet.SourceShipId.IsNull && targetBullet.SourceShipId == bullet.SourceShipId) continue;
                    targetAllegiance = targetBullet.Definition.FriendlyFire ? Allegiance.Neutral : targetBullet.Allegiance;
                    candidate.TargetPriority = ShapeHitPriority.Hull;
                    candidate.Target = targetBullet.Id;
                    candidate.TargetHandle = GetHandle(targetIndex);
                    candidate.TargetHitPoints = targetBullet.HitPoints;
                    targetPosition = world.GetBulletPosition(targetBullet.Body);
                    targetScale = targetBullet.Scale;
                    if (definition.Payload.Devour) devouredHitPoints = targetBullet.Definition.HitPoints;
                }
                else
                {
                    if (!shapes.TryGet(hit.Target.Shape, out var target)) continue;
                    var ship = ships.Get(target.Owner);
                    var segment = ship == null ? segments.Get(target.Owner) : null;
                    var bot = bots?.Get(target.Owner);
                    var satellite = satellites?.Get(target.Owner);
                    var asteroid = asteroids?.Get(target.Owner);
                    if (ship == null && segment == null && bot == null && satellite == null && asteroid == null) continue;
                    if (definition.FriendlyFire && (CollisionFilters.IsSource(bullet.SourceShipId, ship, segment) ||
                        bot?.ShipId == bullet.SourceShipId || satellite?.Ship.Id == bullet.SourceShipId)) continue;
                    targetAllegiance = ship?.Allegiance ?? segment?.Allegiance ?? bot?.Allegiance ?? satellite?.Allegiance ??
                        asteroid.Allegiance;
                    // A satellite dies and respawns, so nothing sticks to it: the bullet hits it as any other target.
                    if ((definition.IsSticky || definition.IsHarpoon) && !bullet.Stuck && bullet.TargetId.IsNull && satellite == null)
                        _items[index].TargetId = target.OwnerId;

                    // A black hole collapses at a starbase or a Special ship: it stops there. It devours an asteroid
                    // and flies on.
                    if (definition.Payload.Devour && ship != null && !ship.IsDrone && !ship.IsDecoy &&
                            ship.Definition.TeleportImmune && target.Priority != ShapeHitPriority.Shield)
                        candidate.AttackerPassThrough = false;
                    candidate.TargetPriority = target.Priority;
                    candidate.Target = target.OwnerId;
                    candidate.TargetShapeOrder = target.Order;
                    candidate.TargetHandle = target.Owner;
                    targetPosition = world.GetPosition(ship?.Body ?? segment?.Body ?? bot?.Body ?? satellite?.Body ?? asteroid.Body);
                    targetScale = ship?.Definition.Scale ?? segment?.Scale ?? bot?.Scale ?? satellite?.Scale ?? asteroid.Scale;
                }

                // The total: a missile target sums every type; stage 9 splits it again for a ship target.
                candidate.Falloff = definition.HasFalloff
                    ? bullet.Falloff(world.Torus.Delta(world.GetBulletPosition(bullet.Body), targetPosition).Length,
                        targetScale)
                    : 1f;
                candidate.Damage = ContactDamage(definition, candidate.Falloff,
                    Allegiances.IsHostile(bullet.Allegiance, targetAllegiance));
                if (definition.HasMomentum && definition.Impact != BulletImpact.OverTime)
                    AddMomentum(ref candidate, definition.Payload, world.GetBulletVelocity(bullet.Body));
                if (definition.Payload.HasRamp)
                    candidate.Damage += definition.Payload.RampTick(RampTicks(bullet, candidate.Target, tick));
                // A black hole kills a bullet with at least its full hit points, so the resolver, the copies and the hit
                // records treat it as any other death by damage.
                if (devouredHitPoints > candidate.Damage) candidate.Damage = devouredHitPoints;
                resolver.Add(candidate);
            }
        }

        // Stage 8. Physics never hits the body a bullet rides on, but legacy keeps a stuck sticky bullet inside its
        // target's collider, so its damage over time goes on. Each step a stuck OverTime bullet adds one contact on its
        // target's first shape, at time 0, without a physics query.
        public void CollectStuckHits(long tick, PhysicsWorld world, EntityRegistry entities, ShapeTable shapes, ShipStore ships,
            TailSegmentStore segments, ContactResolver resolver, RepairBots bots = null, Asteroids asteroids = null)
        {
            for (var i = 0; i < _count; ++i)
            {
                ref readonly var bullet = ref _items[i];
                if (!bullet.IsAlive || !bullet.Stuck || bullet.PendingRemoval != RemovalReason.None ||
                    bullet.Definition.Impact != BulletImpact.OverTime || !entities.TryGet(bullet.TargetId, out var handle))
                    continue;

                var ship = ships.Get(handle);
                var segment = ship == null ? segments.Get(handle) : null;
                var bot = bots?.Get(handle);
                var asteroid = asteroids?.Get(handle);
                ShapeId shape;
                if (ship != null && ship.ShapeCount > 0) shape = ship.GetShape(0);
                else if (segment != null) shape = segment.Shape;
                else if (bot != null) shape = bot.Shape;
                else if (asteroid != null) shape = asteroid.Shape;
                else continue;
                if (!shapes.TryGet(shape, out var target)) continue;
                if (bullet.Definition.FriendlyFire && (CollisionFilters.IsSource(bullet.SourceShipId, ship, segment) || bot?.ShipId == bullet.SourceShipId)) continue;

                resolver.Add(new ContactCandidate
                {
                    Time = 0f,
                    Kind = ContactKind.Hit,
                    Attacker = bullet.Id,
                    Source = ContactSource.Overlap,
                    AttackerHandle = GetHandle(i),
                    AttackerPassThrough = true,
                    OncePerTargetEntity = true,
                    DamageType = bullet.Definition.Payload.PrimaryDamageType,
                    Point = world.GetBulletPosition(bullet.Body),
                    TargetPriority = target.Priority,
                    Target = target.OwnerId,
                    TargetShapeOrder = target.Order,
                    TargetHandle = target.Owner,
                    Falloff = 1f,
                    Damage = ContactDamage(bullet.Definition, 1f, Allegiances.IsHostile(bullet.Allegiance,
                        ship?.Allegiance ?? segment?.Allegiance ?? bot?.Allegiance ?? asteroid.Allegiance)) +
                        bullet.Definition.Payload.RampTick(RampTicks(bullet, target.OwnerId, tick)),
                });
            }
        }

        // One hit's damage of every damage entry after the falloff, and repair's on a hostile target; one tick of it for
        // OverTime (ImpactPayload.ContactDamage). A ship takes the types one by one.
        internal static float ContactDamage(BulletDefinition definition, float falloff, bool hostile) =>
            definition.Payload.ContactDamage(definition.Impact == BulletImpact.OverTime ? Battle.TickDuration : 1f,
                definition.HasFalloff ? falloff : 1f, hostile);

        // The ramp ticks of a bullet's contact over time: the ticks since its first tick; 0 for a new contact
        // (legacy ProgressiveDamageAction restarts at IsNew). Stage 8 reads the previous tick's state; stage 9 after
        // TouchRamp. Per target: legacy shares one ramp among every target of the bullet
        // (docs/combat_simulator/behaviour_changes.md).
        internal static long RampTicks(in BulletEntity bullet, EntityId target, long tick) =>
            bullet.Ramps != null && bullet.Ramps.TryGetValue(target, out var contact) && contact.Last >= tick - 1
                ? tick - contact.Start : 0L;

        // Stage 9: an accepted contact of a bullet with a ramp goes on, or starts in this tick.
        internal static void TouchRamp(ref BulletEntity bullet, EntityId target, long tick)
        {
            if (bullet.Ramps == null) bullet.Ramps = new Dictionary<EntityId, RampContact>();
            if (!bullet.Ramps.TryGetValue(target, out var contact) || contact.Last < tick - 1) contact.Start = tick;
            contact.Last = tick;
            bullet.Ramps[target] = contact;
        }

        // The Impulse effects of a contact (not over time): the candidate takes the momentum from the attacker's velocity
        // at the hit, and its damage joins the total. No falloff applies.
        internal static void AddMomentum(ref ContactCandidate candidate, ImpactPayload payload, Vec2 velocity)
        {
            candidate.Momentum = payload.Momentum(velocity);
            candidate.Velocity = velocity;
            var entries = payload.Entries;
            for (var i = 0; i < entries.Count; ++i)
                if (entries[i].Kind == ImpactKind.Impulse)
                    candidate.Damage += (entries[i].Power * velocity).Length * entries[i].Factor;
        }

        // Stage 9. Damage of an accepted hit on a missile; a stale or non-bullet handle is ignored.
        public void AddDamage(EntityHandle handle, float damage)
        {
            if (TryGet(handle, out var index)) _items[index].PendingDamage += damage;
        }

        // Stage 10. One pass, in the order stage 9 accepted the hits, as the resolver summed them.
        public void ApplyDamage(BattleSetup setup)
        {
            for (var i = 0; i < _count; ++i)
            {
                ref var bullet = ref _items[i];
                if (!bullet.IsAlive || !(bullet.PendingDamage > 0f)) continue;
                if (setup.IsLocalOwner(bullet.Owner)) bullet.HitPoints -= bullet.PendingDamage;
                bullet.PendingDamage = 0f;
            }
        }

        // Stage 11. A missile without hit points dies; a bullet expires after the physics of its last tick.
        // A death in the same tick wins over the expiry. A shot beam expires as a bullet does. A remote aura or
        // restoring bullet waits for its owner's removal record.
        public void MarkDeaths(long tick, BattleSetup setup)
        {
            for (var i = 0; i < _count; ++i)
            {
                ref var bullet = ref _items[i];
                if (!bullet.IsAlive || bullet.PendingRemoval != RemovalReason.None) continue;

                if (bullet.IsBeam)
                {
                    if (bullet.ExpiryTick == tick) bullet.PendingRemoval = RemovalReason.Expiry;
                }
                else if (bullet.Definition.IsMissile && bullet.HitPoints <= 0f && setup.IsLocalOwner(bullet.Owner))
                    bullet.PendingRemoval = RemovalReason.Death;
                else if (bullet.ExpiryTick == tick && (!bullet.Definition.HasOwnerLifetime || setup.IsLocalOwner(bullet.Owner)))
                    bullet.PendingRemoval = RemovalReason.Expiry;
            }
        }

        // Stage 12. The indices of marked bullets, of bullets with pending Hit triggers and of bullets with Cooldown
        // triggers, in entity ID order, so the events do not depend on storage. Insertion sort: it allocates nothing, and
        // few bullets leave in one tick.
        public void CollectRemovals(List<int> result)
        {
            result.Clear();
            for (var i = 0; i < _count; ++i)
            {
                if (!_items[i].IsAlive || (_items[i].PendingRemoval == RemovalReason.None && _items[i].PendingHits == 0 &&
                    (_items[i].TriggerConditions & BulletTriggerConditions.Cooldown) == 0))
                    continue;

                var id = _items[i].Id.Value;
                var position = result.Count;
                result.Add(i);
                while (position > 0 && _items[result[position - 1]].Id.Value > id)
                {
                    result[position] = result[position - 1];
                    --position;
                }
                result[position] = i;
            }
        }

        private BulletEntity[] _items = new BulletEntity[64];
        private int _count;
        private int[] _free = new int[64];
        private int _freeCount;

        // Store index per physics bullet index. Valid only when the entry's Body matches.
        private int[] _byBody = new int[64];
    }
}
