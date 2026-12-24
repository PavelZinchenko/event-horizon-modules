namespace CombatSimulation.Core
{
    // A ship resource: legacy Energy (IResourcePoints.cs), stored as an absolute value.
    // Armor repairs only with a positive rate; at rate 0 a spend never starts a delay.
    internal struct ResourcePool
    {
        public float Value;
        public float Max;
        public float RechargeRate;
        public float RechargeDelay;
        public float RechargeRateOnDelay;

        // Seconds left before the recharge resumes.
        public float DelayRemaining;

        // Starts full, with no delay.
        public static ResourcePool Create(in ResourceDefinition definition) => new ResourcePool
        {
            Value = definition.Max,
            Max = definition.Max,
            RechargeRate = definition.RechargeRate,
            RechargeDelay = definition.RechargeDelay,
            RechargeRateOnDelay = definition.RechargeRateOnDelay,
        };

        public static ResourcePool CreateArmor(float max) => new ResourcePool { Value = max, Max = max };

        public float Deficit => Max - Value;

        // The part of the step inside the delay recharges at RechargeRateOnDelay, the rest at RechargeRate.
        public void Update(float dt)
        {
            if (DelayRemaining > dt)
            {
                DelayRemaining -= dt;
                if (Max > 0f && RechargeRateOnDelay > 0f) Value = Clamp(Value + dt * RechargeRateOnDelay);
                return;
            }

            var gain = (dt - DelayRemaining) * RechargeRate;
            if (DelayRemaining > 0f) gain += DelayRemaining * RechargeRateOnDelay;
            if (Max > 0f) Value = Clamp(Value + gain);
            DelayRemaining = 0f;
        }

        // True when TryConsume would succeed. A cost of 0 or less always passes, even with an empty or zero-capacity
        // pool. Legacy Energy.TryGet(0) fails there and only some weapons bypass it: a legacy bug.
        public readonly bool CanConsume(float amount) => amount <= 0f || Value > 0f && Value >= amount && Max > 0f;

        // Spends the amount only if it is available. A failed attempt does not touch the delay; a free one changes nothing.
        public bool TryConsume(float amount)
        {
            if (!CanConsume(amount)) return false;
            if (amount <= 0f) return true;

            Value -= amount;
            RestartDelay(amount);
            return true;
        }

        // Spends up to the amount and returns what was removed. A negative amount adds.
        public float Consume(float amount)
        {
            RestartDelay(amount);
            if (!(Max > 0f)) return 0f;

            var before = Value;
            Value = Clamp(Value - amount);
            return before - Value;
        }

        // A loss above 0 restarts the delay of a recharging pool.
        public void RestartDelay(float amount)
        {
            if (amount > 0f && RechargeRate > 0f) DelayRemaining = RechargeDelay;
        }

        private float Clamp(float value) => value < 0f ? 0f : value > Max ? Max : value;
    }
}
