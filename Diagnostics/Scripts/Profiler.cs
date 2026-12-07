namespace GameDiagnostics
{
	// The engine side of ProfilerMarker. Diagnostics.Unity installs Unity's profiler; without one, markers do nothing.
	public interface IProfiler
	{
		object CreateMarker(string name);
		void Begin(object marker);
		void End(object marker);
	}

	public static class Profiler
	{
		public static IProfiler Instance { get; set; }
	}

	// A named section for the profiler that engine-free code can mark. Calls compile only with ENABLE_PROFILER (the
	// Editor and development builds). Create each marker once, in a static field. Begin and End may run on any thread.
	public sealed class ProfilerMarker
	{
		public ProfilerMarker(string name) => Name = name;

		public string Name { get; }

		[System.Diagnostics.Conditional("ENABLE_PROFILER")]
		public void Begin()
		{
			var profiler = Profiler.Instance;
			if (profiler == null) return;

			var binding = _binding;
			if (binding == null || binding.Profiler != profiler)
				_binding = binding = new Binding(profiler, profiler.CreateMarker(Name));
			profiler.Begin(binding.Handle);
		}

		[System.Diagnostics.Conditional("ENABLE_PROFILER")]
		public void End()
		{
			var binding = _binding;
			if (binding != null && binding.Profiler == Profiler.Instance)
				binding.Profiler.End(binding.Handle);
		}

		// Begin now, End at Dispose: 'using var scope = Marker.Auto();' covers every return. A struct: no allocation.
		public Scope Auto()
		{
			Begin();
			return new Scope(this);
		}

		public readonly struct Scope : System.IDisposable
		{
			public Scope(ProfilerMarker marker) => _marker = marker;

			public void Dispose() => _marker?.End();

			private readonly ProfilerMarker _marker;
		}

		// The profiler and its marker, swapped as one reference.
		private sealed class Binding
		{
			public Binding(IProfiler profiler, object handle)
			{
				Profiler = profiler;
				Handle = handle;
			}

			public readonly IProfiler Profiler;
			public readonly object Handle;
		}

		private volatile Binding _binding;
	}
}
