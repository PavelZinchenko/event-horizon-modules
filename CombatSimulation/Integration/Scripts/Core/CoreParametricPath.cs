using System;
using CodeWriter.ExpressionParser;
using CombatSimulation.Core;
using CombatSimulation.Physics;
using GameDatabase.DataModel;
using GameDatabase.Model;
using Utilites;

namespace Combat.Integration.Core
{
    // The formulas of a Parametric controller as a core path (docs/combat_simulator/core_weapons.md, "Parametric
    // bullets"). RANDOM draws from the core's state for the bullet and tick, RANDOM_ONCE from the bullet's seed with one
    // number per formula, so both devices of a duel get the same values. The database compiles a formula when it first
    // runs, so the constructor runs each one: no battle tick compiles. Only one battle thread at a time evaluates the
    // formulas, which keep their argument in a field.
    public sealed class CoreParametricPath : IParametricPath
    {
        private const float DegreesToRadians = (float)(Math.PI / 180.0);

        public CoreParametricPath(BulletController_Parametric controller)
        {
            _controller = controller;
            // A probe keeps RANDOM away from the shared source.
            RandomStateSource.Probe(() => controller.X(0f) + controller.Y(0f) + controller.Rotation(0f) +
                controller.Size(0f) + controller.Length(0f), 0f, out _, out _);
        }

        public ParametricSample Evaluate(float t, uint onceSeed, RandomState random, bool withLength)
        {
            _draws.State = random;
            using (RandomSourceScope.Begin(_draws))
            {
                float x, y, angle, size, length = 0f;
                using (RandomOnceScope.Begin(onceSeed, 0)) x = _controller.X(t);
                using (RandomOnceScope.Begin(onceSeed, 1)) y = _controller.Y(t);
                using (RandomOnceScope.Begin(onceSeed, 2)) angle = _controller.Rotation(t);
                using (RandomOnceScope.Begin(onceSeed, 3)) size = _controller.Size(t);
                if (withLength)
                    using (RandomOnceScope.Begin(onceSeed, 4)) length = _controller.Length(t);
                return new ParametricSample(new Vec2(x, y), angle * DegreesToRadians, size, length);
            }
        }

        private readonly BulletController_Parametric _controller;
        private readonly Draws _draws = new Draws();

        // The core's draws in call order, with the ranges of RandomStateSource.
        private sealed class Draws : IRandomSource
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
}
