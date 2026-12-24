using System;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // ResourceDefinition.RechargeRateOnDelay, docs/combat_simulator/core.md, "Ship resources", item 3. A pool of 100
    // that recharges 10 per second, or 2 per second during its 1 s delay.
    public class RechargeOnDelayTests
    {
        private const float Tolerance = 1e-4f;

        private static ResourcePool Spent(float rateOnDelay)
        {
            var pool = ResourcePool.Create(new ResourceDefinition(100f, 10f, 1f, rateOnDelay));
            Assert.IsTrue(pool.TryConsume(50f));
            Assert.AreEqual(1f, pool.DelayRemaining);
            return pool;
        }

        [Test]
        public void ThePoolRechargesAtTheDelayRateWhileTheDelayRuns()
        {
            var pool = Spent(2f);
            pool.Update(0.5f);
            Assert.AreEqual(51f, pool.Value, Tolerance);
            Assert.AreEqual(0.5f, pool.DelayRemaining, Tolerance);
        }

        // 0.5 s at 2 per second, then 0.5 s at 10 per second.
        [Test]
        public void AStepAcrossTheDelayEndSplitsBetweenTheRates()
        {
            var pool = Spent(2f);
            pool.Update(0.5f);
            pool.Update(1f);
            Assert.AreEqual(57f, pool.Value, Tolerance);
            Assert.AreEqual(0f, pool.DelayRemaining);
        }

        [Test]
        public void WithoutADelayRateThePoolWaits()
        {
            var pool = Spent(0f);
            pool.Update(0.5f);
            Assert.AreEqual(50f, pool.Value);
            pool.Update(1f);
            Assert.AreEqual(55f, pool.Value, Tolerance);
        }

        [Test]
        public void TheDelayRateStopsAtTheMaximumAndTheDelayKeepsRunning()
        {
            var pool = Spent(200f);
            pool.Update(0.5f);
            Assert.AreEqual(100f, pool.Value);
            Assert.AreEqual(0.5f, pool.DelayRemaining, Tolerance);
            Assert.AreEqual(ResourceLevel.Full, ResourceLevel.Of(pool, false), "A full pool reports no delay.");
        }

        // The delay starts only with a positive rate, so a draining pool never uses its delay rate.
        [Test]
        public void ADrainingPoolIgnoresTheDelayRate()
        {
            var pool = ResourcePool.Create(new ResourceDefinition(100f, -1f, 1f, 5f));
            Assert.IsTrue(pool.TryConsume(50f));
            Assert.AreEqual(0f, pool.DelayRemaining);
            pool.Update(1f);
            Assert.AreEqual(49f, pool.Value, Tolerance);
        }

        [Test]
        public void TheDelayRateMustBeFiniteAndNonnegative()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDefinition(100f, 10f, 1f, -1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDefinition(100f, 10f, 1f, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ResourceDefinition(100f, 10f, 1f, float.PositiveInfinity));
        }
    }
}
