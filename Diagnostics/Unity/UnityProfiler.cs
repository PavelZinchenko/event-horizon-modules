namespace GameDiagnostics
{
	// Unity.Profiling.ProfilerMarker behind GameDiagnostics.ProfilerMarker. A marker is boxed once; Begin and End unbox
	// it without allocation.
	public class UnityProfiler : IProfiler
	{
		public static readonly IProfiler Instance = new UnityProfiler();

		public object CreateMarker(string name) => new Unity.Profiling.ProfilerMarker(name);
		public void Begin(object marker) => ((Unity.Profiling.ProfilerMarker)marker).Begin();
		public void End(object marker) => ((Unity.Profiling.ProfilerMarker)marker).End();
	}

	public static class UnityProfilerBootstrap
	{
		[UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
#if UNITY_EDITOR
		[UnityEditor.InitializeOnLoadMethod]
#endif
		private static void Install() => Profiler.Instance = UnityProfiler.Instance;
	}
}
