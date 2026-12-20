using System;
using CombatSimulation.Physics;
using Utilites;

namespace CombatSimulation.Core
{
    // Legacy BulletTriggerCondition. One trigger can hold several: the mapper gives a legacy OutOfAmmo trigger the
    // conditions of the spawn triggers that reached the nesting limit.
    [Flags]
    public enum BulletTriggerConditions : byte
    {
        None = 0,
        Created = 1,
        Destroyed = 2,
        Hit = 4,
        Disarmed = 8,
        Expired = 16,
        Detonated = 32,
        // Legacy OnCooldown: stage 12 runs it for each live bullet, at once and then every CooldownTicks.
        Cooldown = 64,
    }

    // A gameplay trigger of a bullet (legacy BulletTrigger_SpawnBullet, BulletTrigger_Detonate and
    // BulletTrigger_GravityField). Only the owner of the bullet runs spawn and Detonate triggers; every peer runs the
    // fields (PullFields). Sound and visual triggers stay in the view.
    public sealed class BulletTriggerDefinition
    {
        private BulletTriggerDefinition(BulletTriggerConditions conditions, BulletDefinition bullet,
            BulletSpawnPattern pattern, float randomFactor, float cooldown = 0f, float fieldRadius = 0f,
            float fieldAcceleration = 0f)
        {
            if (conditions == BulletTriggerConditions.None || (conditions & ~AllConditions) != 0)
                throw new ArgumentOutOfRangeException(nameof(conditions), "A trigger needs known conditions.");
            if (!(randomFactor >= 0f && randomFactor <= 1f))
                throw new ArgumentOutOfRangeException(nameof(randomFactor), "Random factor must be in [0, 1].");
            // Physics attaches bullets to bodies only.
            if (bullet != null && bullet.AttachedToParent)
                throw new ArgumentException("A child bullet cannot be attached to its parent bullet.", nameof(bullet));

            if (!(cooldown >= 0f) || float.IsInfinity(cooldown))
                throw new ArgumentOutOfRangeException(nameof(cooldown));
            Cooldown = cooldown;
            CooldownTicks = cooldown > 0f ? TickTime.AtLeast(cooldown) : 0;
            FieldRadius = fieldRadius;
            FieldAcceleration = fieldAcceleration;
            Conditions = conditions;
            Bullet = bullet;
            Pattern = pattern;
            RandomFactor = randomFactor;
        }

        // Legacy DetonateAction: a Hit or Expired trigger makes the bullet detonate; other conditions ignore it.
        public static BulletTriggerDefinition Detonate(BulletTriggerConditions conditions) =>
            new BulletTriggerDefinition(conditions, null, null, 0f);

        // Legacy SpawnBulletsAction: Pattern.Count child bullets at the parent's pose.
        public static BulletTriggerDefinition Spawn(BulletTriggerConditions conditions, BulletDefinition bullet,
            BulletSpawnPattern pattern = null, float randomFactor = 0f, float cooldown = 0f) =>
            new BulletTriggerDefinition(conditions, bullet ?? throw new ArgumentNullException(nameof(bullet)),
                pattern ?? BulletSpawnPattern.Single, randomFactor, cooldown);

        // Legacy CreateGravitationAction: a pull field (PullFields) on the bullet or at the beam's ray end, which lives
        // as long as the bullet. Created adds one field; each Hit run adds one; a Cooldown trigger adds one at once and
        // then one every period. Legacy makes a field on a removal condition too, but it dies with its bullet, so the
        // core has no such field.
        public static BulletTriggerDefinition Field(BulletTriggerConditions conditions, float radius, float acceleration,
            float cooldown = 0f)
        {
            if ((conditions & ~FieldConditions) != 0)
                throw new ArgumentOutOfRangeException(nameof(conditions), "A field acts on Created, Hit or Cooldown.");
            if (!(radius > 0f) || float.IsInfinity(radius))
                throw new ArgumentOutOfRangeException(nameof(radius), "Field radius must be positive and finite.");
            if (!(acceleration >= 0f) || float.IsInfinity(acceleration))
                throw new ArgumentOutOfRangeException(nameof(acceleration),
                    "Field acceleration must be finite and not negative.");
            return new BulletTriggerDefinition(conditions, null, null, 0f, cooldown, radius, acceleration);
        }

        public const BulletTriggerConditions FieldConditions = BulletTriggerConditions.Created |
            BulletTriggerConditions.Hit | BulletTriggerConditions.Cooldown;

        public const BulletTriggerConditions AllConditions = BulletTriggerConditions.Created |
            BulletTriggerConditions.Destroyed | BulletTriggerConditions.Hit | BulletTriggerConditions.Disarmed |
            BulletTriggerConditions.Expired | BulletTriggerConditions.Detonated | BulletTriggerConditions.Cooldown;

        public BulletTriggerConditions Conditions { get; }

        // The child bullet; null for a detonation or a field.
        public BulletDefinition Bullet { get; }
        public bool IsSpawn => Bullet != null;
        public bool IsField => FieldRadius > 0f;
        public bool IsDetonate => Bullet == null && !IsField;

        // A field: its radius and its acceleration at the centre.
        public float FieldRadius { get; }
        public float FieldAcceleration { get; }

        // A Cooldown field's count of fields at stage 4 of a tick: its Cooldown runs come at stage 12 of the spawn
        // tick and then every period (every tick without a cooldown), and a run acts from the next tick.
        public int CooldownRuns(long spawnTick, long tick)
        {
            var last = tick - 1 - spawnTick;
            return last < 0 ? 0 : (int)Math.Min(last / Math.Max(CooldownTicks, 1) + 1, int.MaxValue);
        }

        public BulletSpawnPattern Pattern { get; }

        // Legacy BulletStats.RandomFactor of the child: its speed and its lifetime each vary by (r - 0.5) x RandomFactor.
        public float RandomFactor { get; }
        // Legacy ActionWithCooldown, per bullet: the trigger runs again only CooldownTicks after its last run. 0 runs it
        // every time its condition comes.
        public int CooldownTicks { get; }
        public float Cooldown { get; }
    }

    // The Rotation, OffsetX and OffsetY expressions of a legacy spawn trigger, for the expressions the mapper cannot
    // sample into spans. The game implements it with the database formulas; tests use a fixture.
    public interface ISpawnExpressions
    {
        // Child index i. random: the draws of RANDOM in this evaluation, in call order. Returns the turn in radians and
        // the offset; the spans are not read. A value that is not finite counts as 0.
        SpawnSlot Evaluate(int index, RandomState random);
    }

    // Where the children of one spawn trigger start (legacy SpawnBulletsAction with the trigger's Rotation, OffsetX and
    // OffsetY expressions of the child index). Child i turns by Rotation + RotationSpan x r from the parent's heading,
    // and starts at the offset (X + XSpan x r', Y + YSpan x r'') in that turned frame. Each r is a draw of the child
    // (a legacy RANDOM(a, b) call becomes a span); the mapper samples the expressions. An expression it cannot sample
    // (several calls, RANDOM_INT, not linear) runs for each child instead (Expressions).
    public sealed class BulletSpawnPattern
    {
        public static readonly BulletSpawnPattern Single = new BulletSpawnPattern(new[] { new SpawnSlot() });

        public BulletSpawnPattern(int count, ISpawnExpressions expressions)
        {
            if (count < 1)
                throw new ArgumentOutOfRangeException(nameof(count), "A pattern needs at least one child.");
            Expressions = expressions ?? throw new ArgumentNullException(nameof(expressions));
            _count = count;
        }

        public BulletSpawnPattern(SpawnSlot[] slots)
        {
            if (slots == null || slots.Length == 0)
                throw new ArgumentOutOfRangeException(nameof(slots), "A pattern needs at least one child.");
            foreach (var slot in slots)
                if (!Finite(slot.Rotation) || !Finite(slot.RotationSpan) || !Finite(slot.Offset.X) ||
                    !Finite(slot.Offset.Y) || !Finite(slot.OffsetSpan.X) || !Finite(slot.OffsetSpan.Y))
                    throw new ArgumentOutOfRangeException(nameof(slots), "Pattern values must be finite.");
            _slots = (SpawnSlot[])slots.Clone();
            _count = _slots.Length;
        }

        public int Count => _count;
        // A pattern of slots only.
        public SpawnSlot this[int index] => _slots[index];
        // Null for a pattern of slots.
        public ISpawnExpressions Expressions { get; }

        // Child i of a pattern of expressions: its turn and offset, without spans.
        internal SpawnSlot Evaluate(int index, RandomState random)
        {
            var slot = Expressions.Evaluate(index, random);
            return new SpawnSlot(OrZero(slot.Rotation), 0f, new Vec2(OrZero(slot.Offset.X), OrZero(slot.Offset.Y)), Vec2.Zero);
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static float OrZero(float value) => Finite(value) ? value : 0f;

        private readonly SpawnSlot[] _slots;
        private readonly int _count;
    }

    // One child of a pattern. Angles in radians, offsets in units.
    public readonly struct SpawnSlot
    {
        public readonly float Rotation;
        public readonly float RotationSpan;
        public readonly Vec2 Offset;
        public readonly Vec2 OffsetSpan;

        public SpawnSlot(float rotation, float rotationSpan, Vec2 offset, Vec2 offsetSpan)
        {
            Rotation = rotation;
            RotationSpan = rotationSpan;
            Offset = offset;
            OffsetSpan = offsetSpan;
        }
    }
}
