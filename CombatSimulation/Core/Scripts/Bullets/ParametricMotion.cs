using System;
using CombatSimulation.Physics;
using Utilites;

namespace CombatSimulation.Core
{
    // The path of a Parametric bullet (legacy BulletController_Parametric): its pose relative to its anchor at time t.
    // The game implements it with the database formulas; tests use a fixture.
    public interface IParametricPath
    {
        // t: seconds since the anchor. onceSeed: fixed for the bullet (RANDOM_ONCE). random: the draws of RANDOM in this
        // evaluation, in call order. withLength: false when the bullet has no ray, so Length need not run. A value that
        // is not finite keeps the bullet's last value (ParametricMotion).
        ParametricSample Evaluate(float t, uint onceSeed, RandomState random, bool withLength);
    }

    public readonly struct ParametricSample
    {
        // The offset in the anchor's frame, the turn from the anchor's heading in radians, the size factor (negative
        // mirrors the bullet) and the ray length of a beam bolt.
        public readonly Vec2 Offset;
        public readonly float Angle;
        public readonly float Size;
        public readonly float Length;

        public ParametricSample(Vec2 offset, float angle, float size, float length)
        {
            Offset = offset;
            Angle = angle;
            Size = size;
            Length = length;
        }
    }

    // Parametric bullets (docs/combat_simulator/core_weapons.md, "Parametric bullets"). The pose at the end of tick k is
    // the anchor plus the path at t = (k - anchor tick) x dt. The anchor tick is the spawn tick; a beam bolt with a speed
    // anchors in the tick after its launch, at its pose then. A spawn takes the path at t = 0 at once; stage 4 of each
    // later tick sets the velocity toward the next pose, so physics sweeps the path, and Push, Impulse and children read
    // that velocity. An attached bullet moves its local pose on its carrier the same way.
    internal static class ParametricMotion
    {
        // Below this radius the bullet has no contacts; physics needs a positive radius.
        private const float MinRadius = 1e-4f;

        public static long AnchorTick(in BulletEntity bullet) => bullet.SpawnTick +
            (bullet.Definition.HasGrowth ? bullet.Definition.GrowthTicks(bullet.SpeedScale) + 1 : 0);

        // A bullet created or re-aimed in the present tick. position and velocity: its state in the present tick before
        // stage 4 (a free bullet: world; attached: its barrel pose on the carrier). A spawn in the present tick takes the
        // path at t = 0; a late record (stage 1) takes the pose of the end of the last tick, and stage 4 moves it on. A
        // beam bolt that still grows keeps its line.
        public static void Start(BattleWorld world, ref BulletEntity bullet, Vec2 position, float angle, Vec2 velocity)
        {
            bullet.PathOffset = Vec2.Zero;
            bullet.PathAngle = 0f;
            bullet.PathSize = 1f;
            bullet.PathLength = 0f;
            bullet.PathHidden = false;
            bullet.SizeFactor = 1f;
            bullet.Anchored = false;

            var tick = world.Tick;
            var last = bullet.SpawnTick >= tick ? tick : tick - 1;
            var anchorTick = AnchorTick(bullet);
            if (last < anchorTick) return;

            // A late bolt record after its launch: its line from the anchor tick (RocketSteering.Advance) ran with the
            // flight velocity.
            if (bullet.Definition.HasGrowth)
                position = world.Physics.Torus.Wrap(position - (tick - anchorTick) * Battle.TickDuration * velocity);
            bullet.AnchorPosition = position;
            bullet.AnchorAngle = angle;
            bullet.Anchored = true;
            Evaluate(world, ref bullet, last, anchorTick);

            var physics = world.Physics;
            var pose = Target(ref bullet);
            if (bullet.Definition.AttachedToParent)
                physics.AttachBullet(bullet.Body, physics.GetBulletParent(bullet.Body), pose);
            else
            {
                physics.SetBulletPose(bullet.Body, pose.P, pose.Q.Angle);
                physics.SetBulletVelocity(bullet.Body, Vec2.Zero);
            }
            Resize(physics, ref bullet, true);
        }

        // Stage 4, in every tick after the spawn tick.
        public static void Update(BattleWorld world, ref BulletEntity bullet, long tick)
        {
            var anchorTick = AnchorTick(bullet);
            if (tick < anchorTick) return;
            var physics = world.Physics;
            if (!bullet.Anchored)
            {
                bullet.AnchorPosition = physics.GetBulletPosition(bullet.Body);
                bullet.AnchorAngle = physics.GetBulletRotation(bullet.Body).Angle;
                bullet.Anchored = true;
            }

            Evaluate(world, ref bullet, tick, anchorTick);
            var pose = Target(ref bullet);
            if (bullet.Definition.AttachedToParent)
            {
                // A bullet whose carrier is gone came free; it leaves with its ship.
                if (!physics.GetBulletParent(bullet.Body).IsNull) physics.MoveAttachedBullet(bullet.Body, pose);
            }
            else
            {
                var position = physics.GetBulletPosition(bullet.Body);
                physics.SetBulletPose(bullet.Body, position, pose.Q.Angle);
                physics.SetBulletVelocity(bullet.Body, physics.Torus.Delta(position, pose.P) * (1f / Battle.TickDuration));
            }
            Resize(physics, ref bullet);
        }

        // Stage 5. Legacy: an attached bullet is a child of its weapon platform, so its anchor turns with an aiming
        // barrel. The path keeps its local pose; stage 4 of the next tick moves it from the new anchor.
        public static void MoveAnchor(ref BulletEntity bullet, Vec2 position, float angle)
        {
            if (!bullet.Anchored) return;
            bullet.AnchorPosition = position;
            bullet.AnchorAngle = angle;
        }

        // The ray of a beam bolt on its path: the formula's length, shorter in the last ticks of a bolt with a speed
        // (approved: the smaller of the two; legacy MovingBeamController takes the tail length instead).
        public static float RayLength(in BulletEntity bullet, long tick)
        {
            var length = bullet.PathLength;
            if (!bullet.Definition.HasGrowth) return length;
            var left = bullet.Speed * (bullet.ExpiryTick - tick + 1) * Battle.TickDuration;
            return left < length ? left : length;
        }

        private static void Evaluate(BattleWorld world, ref BulletEntity bullet, long tick, long anchorTick)
        {
            var definition = bullet.Definition;
            var seed = world.Setup.MatchSeed;
            var once = CounterRandom.Create(seed, bullet.Id, 0, RandomPurpose.ParametricOnce);
            var random = CounterRandom.Create(seed, bullet.Id, tick, RandomPurpose.ParametricRandom);
            var sample = definition.Path.Evaluate((tick - anchorTick) * Battle.TickDuration, once.NextUint(), random,
                definition.IsBeamBolt);

            if (IsFinite(sample.Offset.X) && IsFinite(sample.Offset.Y)) bullet.PathOffset = sample.Offset;
            if (IsFinite(sample.Angle)) bullet.PathAngle = sample.Angle;
            bullet.PathHidden = !IsFinite(sample.Size) || !(Math.Abs(sample.Size) * definition.Radius >= MinRadius);
            if (!bullet.PathHidden) bullet.PathSize = sample.Size;
            if (IsFinite(sample.Length)) bullet.PathLength = Math.Max(0f, sample.Length);
        }

        // The pose the path asks for: world for a free bullet, local to the carrier for an attached one.
        private static Pose Target(ref BulletEntity bullet)
        {
            var anchor = Rot.FromAngle(bullet.AnchorAngle);
            return new Pose(bullet.AnchorPosition + anchor.Rotate(bullet.PathOffset),
                Rot.FromAngle(bullet.AnchorAngle + bullet.PathAngle));
        }

        // A circle scales its centre and radius; a negative size mirrors the centre. A hidden bullet keeps its last
        // circle and takes no contacts; the view gets size 0. A beam bolt's body touches nothing, so only its view
        // scales.
        private static void Resize(PhysicsWorld physics, ref BulletEntity bullet, bool setFilter = false)
        {
            var definition = bullet.Definition;
            var wasHidden = bullet.SizeFactor == 0f;
            bullet.SizeFactor = bullet.PathHidden ? 0f : bullet.PathSize;
            if (definition.IsBeamBolt) return;

            if (!bullet.PathHidden)
            {
                var size = bullet.PathSize;
                physics.SetBulletCircle(bullet.Body, new Circle(definition.CircleCenter * size, definition.Radius * Math.Abs(size)));
            }
            if (setFilter || bullet.PathHidden != wasHidden)
                physics.SetBulletFilter(bullet.Body, CollisionFilters.Of(bullet));
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
