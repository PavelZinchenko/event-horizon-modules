using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Pose at the owner's spawn stage, not the end-of-tick snapshot pose.
    public readonly struct SpawnPose
    {
        public readonly Vec2 Position;
        public readonly float Angle;
        public readonly Vec2 LinearVelocity;
        public readonly float AngularVelocity;

        public SpawnPose(Vec2 position, float angle, Vec2 linearVelocity, float angularVelocity = 0f)
        {
            Position = position;
            Angle = angle;
            LinearVelocity = linearVelocity;
            AngularVelocity = angularVelocity;
        }
    }

    public readonly struct UnitRecord
    {
        public readonly UnitId UnitId;
        public readonly int Revision;
        public readonly UnitStatus PreviousStatus;
        public readonly UnitStatus Status;
        public readonly UnitTransitionReason Reason;
        public readonly uint DeploymentCount;
        public readonly long DeploymentOrder;
        public readonly float ArmorDeficit;
        public readonly float ShieldDeficit;
        public readonly float DamageFraction;

        public UnitRecord(UnitId rosterId, int revision, UnitStatus previousStatus, UnitStatus status,
            UnitTransitionReason reason, uint deploymentCount, long deploymentOrder,
            float armorDeficit, float shieldDeficit, float damageFraction)
        {
            UnitId = rosterId;
            Revision = revision;
            PreviousStatus = previousStatus;
            Status = status;
            Reason = reason;
            DeploymentCount = deploymentCount;
            DeploymentOrder = deploymentOrder;
            ArmorDeficit = armorDeficit;
            ShieldDeficit = shieldDeficit;
            DamageFraction = damageFraction;
        }
    }

    public enum OwnerOperationKind : byte { Unit, DroneSpawn, Removal, BulletSpawn, Retreat, MissileTarget, Allegiance, DeviceUse, TurretTarget }

    // One logical commit. A roster operation includes its entity spawn/removal, never a second message.
    // Sequence starts at 1 per owner and covers this batch only (hits have their own sequence).
    // Tick is the owner's commit/spawn tick. The receiving presentation event uses its local apply tick.
    public readonly struct OwnerOperation
    {
        public readonly BattleId BattleId;
        public readonly int Owner;
        public readonly ulong Sequence;
        public readonly long Tick;
        public readonly OwnerOperationKind Kind;
        public readonly EntityId EntityId;
        public readonly UnitRecord Unit;
        public readonly DroneBayKey? BayKey;
        public readonly EntityId ParentId;
        public readonly SpawnPose Pose;
        public readonly RemovalReason RemovalReason;

        // A unit's Killed change or a removal with reason Death (step 6f-f): the view's death effect. Normal otherwise.
        public readonly DeathEffect DeathEffect;

        // Bullet spawns: the identity inputs of SpawnIdentity.CreateChild besides parent and tick. Device uses: the device.
        public readonly int DeviceIndex;
        public readonly int BarrelIndex;
        public readonly uint SpawnSequence;

        // Plain projectile spawns only (network plan, P1): Pose holds the owner's muzzle position and launch angle.
        public readonly bool HasLaunchPose;

        // Missile or turret target changes: the new target, or null. A sticky bullet may name a
        // tail segment (phase 5, step 5a).
        public readonly EntityId TargetId;
        public readonly bool TargetIsSegment;

        // Allegiance changes only (D13).
        public readonly Allegiance Allegiance;

        // Device uses only (phase 5, step 7): the use started at the tick, else it ended.
        public readonly bool UseStarted;

        // Bullet spawns of a charging weapon only (phase 5, step 4f, H7): the charge ticks of the shot; 0 otherwise.
        public readonly int ChargeTicks;

        private OwnerOperation(BattleId battleId, int owner, ulong sequence, long tick, OwnerOperationKind kind,
            EntityId entityId, UnitRecord roster = default, DroneBayKey? bayKey = null, EntityId parentId = default,
            SpawnPose pose = default, RemovalReason removalReason = RemovalReason.None,
            int deviceIndex = 0, int barrelIndex = 0, uint spawnSequence = 0, bool hasLaunchPose = false,
            EntityId targetId = default, Allegiance allegiance = default, bool useStarted = false, int chargeTicks = 0,
            bool targetIsSegment = false, DeathEffect deathEffect = DeathEffect.Normal)
        {
            DeathEffect = deathEffect;
            TargetIsSegment = targetIsSegment;
            ChargeTicks = chargeTicks;
            UseStarted = useStarted;
            Allegiance = allegiance;
            HasLaunchPose = hasLaunchPose;
            TargetId = targetId;
            DeviceIndex = deviceIndex;
            BarrelIndex = barrelIndex;
            SpawnSequence = spawnSequence;
            BattleId = battleId;
            Owner = owner;
            Sequence = sequence;
            Tick = tick;
            Kind = kind;
            EntityId = entityId;
            Unit = roster;
            BayKey = bayKey;
            ParentId = parentId;
            Pose = pose;
            RemovalReason = removalReason;
        }

        public static OwnerOperation UnitChange(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, UnitRecord roster, SpawnPose pose = default, DeathEffect deathEffect = DeathEffect.Normal) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.Unit, entityId, roster, pose: pose,
                deathEffect: deathEffect);

        public static OwnerOperation DroneLaunch(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, DroneBayKey bayKey, EntityId parentId, SpawnPose pose) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.DroneSpawn, entityId,
                bayKey: bayKey, parentId: parentId, pose: pose);

        // A drone includes its bay; a projectile or beam has no bay. Unit ships use UnitChange.
        public static OwnerOperation Remove(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, RemovalReason reason, DroneBayKey? bayKey = null, DeathEffect deathEffect = DeathEffect.Normal) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.Removal, entityId,
                bayKey: bayKey, removalReason: reason, deathEffect: deathEffect);

        // A fire confirmation: one projectile or beam the owner created. A plain projectile carries its launch: the
        // muzzle position and the launch angle (P1); the receiver aims its copy with them. Beams and homing projectiles
        // carry none; the receiver places a missing one from its own spawn history of the parent.
        public static OwnerOperation BulletFired(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, EntityId parentId, int deviceIndex, int barrelIndex, uint spawnSequence,
            int chargeTicks = 0) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.BulletSpawn, entityId,
                parentId: parentId, deviceIndex: deviceIndex, barrelIndex: barrelIndex, spawnSequence: spawnSequence,
                chargeTicks: chargeTicks);

        public static OwnerOperation BulletFired(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, EntityId parentId, int deviceIndex, int barrelIndex, uint spawnSequence,
            Vec2 muzzle, float angle, int chargeTicks = 0) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.BulletSpawn, entityId,
                parentId: parentId, pose: new SpawnPose(muzzle, angle, Vec2.Zero), deviceIndex: deviceIndex,
                barrelIndex: barrelIndex, spawnSequence: spawnSequence, hasLaunchPose: true, chargeTicks: chargeTicks);

        // A roster ship started its retreat at tick (network plan, G1). It completes Battle.RetreatTicks later.
        // A retreat happens at most once per ship and cannot be cancelled.
        public static OwnerOperation RetreatStarted(BattleId battleId, int owner, ulong sequence, long tick, EntityId entityId) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.Retreat, entityId);

        // A homing projectile's search at tick chose another target, or none (network plan, P3). The receiver's copy
        // takes it and the owner's search schedule; between the owner's records the copy searches locally.
        public static OwnerOperation MissileTargetChanged(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, EntityId targetId, bool targetIsSegment = false) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.MissileTarget, entityId, targetId: targetId,
                targetIsSegment: targetIsSegment);

        // A ship took another allegiance at stage 1 of tick (D13); its bullets and beams take it too.
        public static OwnerOperation AllegianceChanged(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, Allegiance allegiance) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.Allegiance, entityId, allegiance: allegiance);

        // A device of the ship started or ended a use at stage 2 of tick (phase 5, step 7, H8): InfinityStone, WarpDrive.
        public static OwnerOperation DeviceUsed(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, int deviceIndex, bool started) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.DeviceUse, entityId,
                deviceIndex: deviceIndex, useStarted: started);

        // The owner chose a target for this ship's barrel. Copies turn locally but never choose their own target.
        public static OwnerOperation TurretTargetChanged(BattleId battleId, int owner, ulong sequence, long tick,
            EntityId entityId, int barrelIndex, EntityId targetId) =>
            new OwnerOperation(battleId, owner, sequence, tick, OwnerOperationKind.TurretTarget, entityId,
                barrelIndex: barrelIndex, targetId: targetId);
    }

    // "All my operations through tick Tick are sent; the last one has sequence OperationSequence" (0: none yet).
    // Runtime sends it on the reliable ordered stream after the operations of that tick.
    public readonly struct OwnerWatermark
    {
        public readonly BattleId BattleId;
        public readonly int Owner;
        public readonly long Tick;
        public readonly ulong OperationSequence;

        public OwnerWatermark(BattleId battleId, int owner, long tick, ulong operationSequence)
        {
            BattleId = battleId;
            Owner = owner;
            Tick = tick;
            OperationSequence = operationSequence;
        }
    }

    // SenderOwner comes from the peer binding, not from the decoded hit's AttackerOwner field.
    // The hit's own Sequence orders the sender's records.
    public readonly struct InboundHit
    {
        public readonly int SenderOwner;
        public readonly ResolvedHit Hit;

        public InboundHit(int senderOwner, ResolvedHit hit)
        {
            SenderOwner = senderOwner;
            Hit = hit;
        }

        public ulong Sequence => Hit.Sequence;
    }
}
