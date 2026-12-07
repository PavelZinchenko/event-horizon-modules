using System.Diagnostics;
using GameDiagnostics;

namespace CombatSimulation.Physics
{
    // Time of each phase of the last step, for profiling builds. With COMBATSIM_PROFILE the step reads the clock into
    // PhaseTicks; with ENABLE_PROFILER (the Editor and development builds) each phase is a profiler marker. Without
    // either symbol the compiler removes every ProfileMark call.
    public sealed partial class PhysicsWorld
    {
        public static readonly string[] PhaseNames =
        {
            "Margins", "Pairs", "Manifolds", "Separations", "Speculative check", "Solve", "Touching", "Finalize", "Bullets",
        };

        // Stopwatch ticks per phase of the last step, in the order of PhaseNames. Zero without COMBATSIM_PROFILE.
        public long[] PhaseTicks { get; } = new long[PhaseNames.Length];

        // Ends the phase before 'phase' (or starts the step for -1) and starts the next one.
        [Conditional("COMBATSIM_PROFILE")]
        [Conditional("ENABLE_PROFILER")]
        private void ProfileMark(int phase)
        {
#if COMBATSIM_PROFILE
            var now = Stopwatch.GetTimestamp();
            if (phase >= 0) PhaseTicks[phase] = now - _profileTimestamp;
            _profileTimestamp = now;
#endif
            if (phase >= 0) PhaseMarkers[phase].End();
            if (phase + 1 < PhaseMarkers.Length) PhaseMarkers[phase + 1].Begin();
        }

        private static readonly ProfilerMarker[] PhaseMarkers = CreatePhaseMarkers();

        private static ProfilerMarker[] CreatePhaseMarkers()
        {
            var markers = new ProfilerMarker[PhaseNames.Length];
            for (var i = 0; i < markers.Length; ++i)
                markers[i] = new ProfilerMarker("Physics." + PhaseNames[i]);
            return markers;
        }

#if COMBATSIM_PROFILE
        private long _profileTimestamp;
#endif
    }
}
