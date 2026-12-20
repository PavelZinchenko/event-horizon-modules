using System;
using Utilites;

namespace CombatSimulation.Core
{
    // What a random draw is for. A new purpose is appended; existing values never change.
    internal enum RandomPurpose : uint
    {
        SpawnPlacement = 1,
        WeaponSpread = 2,

        // A child bullet: pattern rotation, offset X, offset Y, speed, lifetime, in this order.
        ChildSpawn = 3,

        // A clone: its direction from the mothership, in whole degrees.
        CloneSpawn = 4,

        // A shot of a weapon with a random factor: speed, lifetime, in this order.
        ShotVariation = 5,

        // A beam's spread angle in one tick.
        BeamJitter = 6,

        // A homing search's camouflage roll for one candidate.
        MissileDodge = 7,

        // A decoy: its lifetime share, and its spin in whole degrees per second.
        DecoyLifetime = 8,
        DecoySpin = 9,

        // A battle mode's draw (ModeContext.Random): entity 0, then the mode's own purpose.
        Mode = 10,

        // A Parametric bullet: the seed of its RANDOM_ONCE values (tick 0), and the RANDOM draws of one tick's path.
        ParametricOnce = 11,
        ParametricRandom = 12,

        // A child bullet whose spawn trigger evaluates its expressions (ISpawnExpressions): the RANDOM draws, in call
        // order.
        ChildSpawnExpression = 13,
    }

    // Counter-based random: a draw is a function of match seed, entity, tick and purpose.
    // A shared sequence would diverge after one extra call on one device; a counter-based state cannot.
    internal static class CounterRandom
    {
        private const byte Tag = 3;

        // Tag 3, seed u64, entity u64, tick u64, purpose u32. The caller draws a fixed sequence from the state.
        internal static RandomState Create(ulong matchSeed, EntityId entityId, long tick, RandomPurpose purpose)
        {
            if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick));

            var hash = StableHash.Begin(Tag);
            hash = StableHash.Append(hash, matchSeed, 8);
            hash = StableHash.Append(hash, entityId.Value, 8);
            hash = StableHash.Append(hash, (ulong)tick, 8);
            hash = StableHash.Append(hash, (uint)purpose, 4);
            return new RandomState { Value = PcgRandomAlgorithm.InitializeState(StableHash.Mix(hash)) };
        }

        // A draw that also depends on a second entity: the same fields, then other u64.
        internal static RandomState Create(ulong matchSeed, EntityId entityId, long tick, RandomPurpose purpose, EntityId other)
        {
            if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick));

            var hash = StableHash.Begin(Tag);
            hash = StableHash.Append(hash, matchSeed, 8);
            hash = StableHash.Append(hash, entityId.Value, 8);
            hash = StableHash.Append(hash, (ulong)tick, 8);
            hash = StableHash.Append(hash, (uint)purpose, 4);
            hash = StableHash.Append(hash, other.Value, 8);
            return new RandomState { Value = PcgRandomAlgorithm.InitializeState(StableHash.Mix(hash)) };
        }

        // A battle mode's draw: the fields of entity 0 with purpose Mode, then the mode's purpose u32.
        internal static RandomState Create(ulong matchSeed, long tick, uint modePurpose)
        {
            if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick));

            var hash = StableHash.Begin(Tag);
            hash = StableHash.Append(hash, matchSeed, 8);
            hash = StableHash.Append(hash, 0UL, 8);
            hash = StableHash.Append(hash, (ulong)tick, 8);
            hash = StableHash.Append(hash, (uint)RandomPurpose.Mode, 4);
            hash = StableHash.Append(hash, modePurpose, 4);
            return new RandomState { Value = PcgRandomAlgorithm.InitializeState(StableHash.Mix(hash)) };
        }
    }
}
