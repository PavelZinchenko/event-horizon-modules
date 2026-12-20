using System;
using CodeWriter.ExpressionParser;
using CombatSimulation.Core;
using CombatSimulation.Physics;
using GameDatabase.DataModel;
using GameDatabase.Model;
using Utilites;

namespace Combat.Integration.Core
{
    // The Rotation, OffsetX and OffsetY expressions of a spawn trigger that the mapper cannot sample into spans
    // (docs/combat_simulator/core_weapons.md, "Bullet triggers"). RANDOM and RANDOM_INT draw from the core's state for
    // the child, so a replay gets the same children; RANDOM_ONCE draws as RANDOM, as legacy outside a seed scope. The
    // database compiles a formula when it first runs, so the constructor runs each one: no battle tick compiles. Only
    // one battle thread at a time evaluates the formulas, which keep their argument in a field.
    public sealed class CoreSpawnExpressions : ISpawnExpressions
    {
        private const float DegreesToRadians = (float)(Math.PI / 180.0);

        public CoreSpawnExpressions(BulletTrigger_SpawnBullet trigger)
        {
            _trigger = trigger;
            // A probe keeps RANDOM away from the shared source.
            RandomStateSource.Probe(() => trigger.Rotation(0) + trigger.OffsetX(0) + trigger.OffsetY(0), 0f, out _, out _);
        }

        // Legacy SpawnBulletsAction runs Rotation, then OffsetX and OffsetY, for each child.
        public SpawnSlot Evaluate(int index, RandomState random)
        {
            _draws.State = random;
            using (RandomSourceScope.Begin(_draws))
            {
                var rotation = _trigger.Rotation(index) * DegreesToRadians;
                var x = _trigger.OffsetX(index);
                var y = _trigger.OffsetY(index);
                return new SpawnSlot(rotation, 0f, new Vec2(x, y), Vec2.Zero);
            }
        }

        private readonly BulletTrigger_SpawnBullet _trigger;
        private readonly CoreExpressionDraws _draws = new CoreExpressionDraws();
    }

    // The core's draws in call order, with the ranges of RandomStateSource.
    internal sealed class CoreExpressionDraws : IRandomSource
    {
        public RandomState State;

        public float Range(float minInclusive, float maxInclusive) =>
            minInclusive + (maxInclusive - minInclusive) * State.NextFloat();

        public int Range(int minInclusive, int maxExclusive)
        {
            if (minInclusive == maxExclusive) return minInclusive;
            if (minInclusive < maxExclusive) return minInclusive + (int)(State.NextUint() % (uint)(maxExclusive - minInclusive));
            return minInclusive - (int)(State.NextUint() % (uint)(minInclusive - maxExclusive));
        }
    }
}
