using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using CombatSimulation.Ai;
using CombatSimulation.Core;
using CombatSimulation.Runtime;
using GameDatabase.Model;
using Unity.Profiling;
using UnityEngine;
using CoreEntityId = CombatSimulation.Core.EntityId;

namespace Combat.Integration.Core
{
    // A battle that steps at the core's fixed rate and counts game time: a pause stops it. Each tick's events are handled
    // in tick order, so no event is lost.
    // On the main thread, a tick's events are handled right after its step. With the worker, the frame's ticks step on
    // a worker thread while Unity renders (from the start of PostLateUpdate), and the next frame handles their snapshot
    // copies, oldest first: the views show the battle one frame later. The main thread and the worker never touch the
    // battle at the same time: the worker steps only between Post and Join, and Join runs at the start of EarlyUpdate,
    // before any script of the frame. Runner joins too, so a command or a read from the main thread waits for the
    // worker. The modes and the pilots run on the worker; a callback that needs Unity goes through OnMainThread.
    // With the worker, the pilots with a delay of two or more ticks think on a pilot thread too, from the end of a step
    // until the next step ends (BattleRunner.UsePilotWorker). The main thread may run meanwhile, so a pilot touches
    // nothing of the main thread: its side tables are resolved on the worker first, and its broadcasts sit behind a lock.
    public sealed class LocalBattleSource : IBattleSource, IDisposable
    {
        // WebGL has no threads (legacy AiManager runs its controllers on the main thread there too).
#if UNITY_WEBGL
        public static bool WorkerSupported => false;
#else
        public static bool WorkerSupported => true;
#endif

        // worker: step on a worker thread; ignored where WorkerSupported is false.
        public LocalBattleSource(BattleRunner runner, BehaviorTreeFactory trees, int localSide, bool worker = false)
        {
            _runner = runner;
            _trees = trees;
            LocalSide = localSide;
            _runner.BeforePilots = BeforePilots;
            if (!worker || !WorkerSupported)
                return;

            _pilotThread = new PilotThread(() => UnityEngine.Profiling.Profiler.BeginThreadProfiling("Combat", "Pilots"),
                UnityEngine.Profiling.Profiler.EndThreadProfiling);
            _runner.UsePilotWorker(_pilotThread);
            _thread = new Thread(Work) { IsBackground = true, Name = "Combat battle", Priority = System.Threading.ThreadPriority.AboveNormal };
            _thread.Start();
            BattleWorkerLoop.Add(this);
        }

        // Waits for the worker first, so the main thread reads and commands a battle that does not step.
        public BattleRunner Runner
        {
            get
            {
                Join();
                return _runner;
            }
        }

        public int LocalSide { get; }
        public bool IsRunning => !Runner.IsCompleted;

        // A local battle also steps after its result. A worker error stops it.
        public bool IsStepping => !Runner.IsStopped && _error == null;

        public long CommandTick => Runner.Tick;
        public bool IsRemote => false;

        // With the worker: the place of the snapshots that this frame handled, from the frame that stepped them.
        public float Alpha => _thread != null ? _shownAlpha : Mathf.Clamp01(_accumulator / Battle.TickDuration);

        public void Run(IBattleSink sink, bool playerInput)
        {
            if (_thread == null)
            {
                RunHere(sink, playerInput);
                return;
            }

            Join();
            if (!Drain(sink))
                return;

            ReportError();
            _shownAlpha = _alpha;
            if (!IsStepping)
                return;

            _sink = sink;
            _batchInput = playerInput;
            _batchSteps = DueSteps();
            _alpha = Mathf.Clamp01(_accumulator / Battle.TickDuration);
        }

        // One tick: the mode's commands, step, then handle the tick's events before the next step. With the worker, the
        // frame's copies are handled first, and this tick steps on the main thread.
        public void Step(IBattleSink sink, bool playerInput)
        {
            if (_thread != null)
            {
                Join();
                if (!Drain(sink))
                    return;
            }

            if (!IsStepping)
                return;

            StepRunner(sink, playerInput);
            sink.Process(_runner.Snapshot);
        }

        // Main thread: waits until the worker has stepped its ticks. It runs the worker's OnMainThread calls meanwhile.
        // Nothing without the worker, on the worker itself, or inside such a call: the worker waits for it, so the call
        // may read the battle.
        public void Join()
        {
            if (_thread == null || _busy == false || _inCall || Thread.CurrentThread == _thread)
                return;

            using var _ = JoinMarker.Auto();
            while (true)
            {
                Func<object> call;
                lock (_lock)
                {
                    while (_busy && _call == null)
                        Monitor.Wait(_lock);
                    if (_call == null)
                        return;
                    call = _call;
                    _call = null;
                }

                object result = null;
                ExceptionDispatchInfo error = null;
                _inCall = true;
                try
                {
                    result = call();
                }
                catch (Exception exception)
                {
                    error = ExceptionDispatchInfo.Capture(exception);
                }
                finally
                {
                    _inCall = false;
                }

                lock (_lock)
                {
                    _callResult = result;
                    _callError = error;
                    _callDone = true;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        // A callback of the step that needs the main thread (the mapper builds a ship with Unity's resources). On the
        // worker it waits for the main thread's next Join, at the latest the next frame's EarlyUpdate; elsewhere it runs
        // at once.
        public T OnMainThread<T>(Func<T> call)
        {
            if (_thread == null || Thread.CurrentThread != _thread)
                return call();

            object result;
            ExceptionDispatchInfo error;
            lock (_lock)
            {
                _call = () => call();
                _callDone = false;
                Monitor.PulseAll(_lock);
                while (!_callDone)
                    Monitor.Wait(_lock);
                result = _callResult;
                error = _callError;
                _callResult = null;
                _callError = null;
            }

            error?.Throw();
            return (T)result;
        }

        public void TakeBroadcasts(long tick, Action<CoreEntityId, string, ColorData> show) { }

        // Stops the worker after its ticks, then the pilot thread after its job; their copies and frames are dropped.
        public void Dispose()
        {
            if (_thread == null || _disposed)
                return;

            _disposed = true;
            BattleWorkerLoop.Remove(this);
            Join();
            lock (_lock)
            {
                _stopping = true;
                Monitor.PulseAll(_lock);
            }
            _thread.Join();
            _pilotThread.Dispose();
        }

        // Start of PostLateUpdate: the worker steps the ticks that Run counted in this frame.
        internal void Post()
        {
            if (_batchSteps == 0 || _disposed)
                return;

            lock (_lock)
            {
                _postedSteps = _batchSteps;
                _postedInput = _batchInput;
                _busy = true;
                Monitor.PulseAll(_lock);
            }
            _batchSteps = 0;
        }

        private void RunHere(IBattleSink sink, bool playerInput)
        {
            if (!IsStepping)
                return;

            _accumulator += Time.deltaTime;
            var steps = 0;
            while (_accumulator >= Battle.TickDuration && IsStepping)
            {
                if (steps == MaxStepsPerFrame)
                {
                    // A long frame drops the rest instead of catching up later.
                    _accumulator = 0f;
                    break;
                }

                _accumulator -= Battle.TickDuration;
                Step(sink, playerInput);
                steps++;
            }
        }

        // The ticks due in this frame, at most MaxStepsPerFrame; a long frame drops the rest.
        private int DueSteps()
        {
            _accumulator += Time.deltaTime;
            var steps = 0;
            while (_accumulator >= Battle.TickDuration)
            {
                if (steps == MaxStepsPerFrame)
                {
                    _accumulator = 0f;
                    break;
                }

                _accumulator -= Battle.TickDuration;
                steps++;
            }

            return steps;
        }

        // The pilots of this step think on the snapshot of the current tick. After the result the mode submits nothing.
        private void StepRunner(IBattleSink sink, bool playerInput)
        {
            if (!_runner.IsCompleted)
                sink.BeforeStep();
            _stepInput = playerInput;
            _runner.Step();
        }

        // Inside the step, while no pilot thinks: the player input of the step's frame, and the side tables for the
        // pilot thread.
        private void BeforePilots(BattleSnapshot snapshot)
        {
            if (_stepInput)
                _trees.OnPlayerInput(snapshot.Tick);
            if (_pilotThread != null)
                _trees.ResolveTables(snapshot);
        }

        // Main thread, the worker idle: hands the copies to the sink, oldest first. False when the sink disposed this
        // source (a new battle in a result handler): its other copies belong to the old battle.
        private bool Drain(IBattleSink sink)
        {
            while (_published.Count > 0)
            {
                var snapshot = _published.Dequeue();
                sink.Process(snapshot);
                _pool.Push(snapshot);
                if (_disposed)
                    return false;
            }

            return !_disposed;
        }

        private void ReportError()
        {
            if (_error == null || _errorReported)
                return;

            _errorReported = true;
            Debug.LogError($"LocalBattleSource: the battle worker stopped at tick {_runner.Tick}; the battle stops.");
            Debug.LogException(_error);
        }

        private void Work()
        {
            UnityEngine.Profiling.Profiler.BeginThreadProfiling("Combat", "Battle worker");
            try
            {
                while (true)
                {
                    int steps;
                    lock (_lock)
                    {
                        while (!_busy && !_stopping)
                            Monitor.Wait(_lock);
                        if (!_busy)
                            return;
                        steps = _postedSteps;
                    }

                    try
                    {
                        for (var i = 0; i < steps && !_runner.IsStopped && _error == null; ++i)
                        {
                            StepRunner(_sink, _postedInput);
                            using (CopyMarker.Auto())
                                _published.Enqueue(_runner.Snapshot.CopyTo(_pool.Count > 0 ? _pool.Pop() : null));
                        }
                    }
                    catch (Exception exception)
                    {
                        _error = exception;
                    }

                    lock (_lock)
                    {
                        _busy = false;
                        Monitor.PulseAll(_lock);
                    }
                }
            }
            finally
            {
                UnityEngine.Profiling.Profiler.EndThreadProfiling();
            }
        }

        private const int MaxStepsPerFrame = 5;

        private static readonly ProfilerMarker JoinMarker = new ProfilerMarker("LocalBattleSource.Join");
        private static readonly ProfilerMarker CopyMarker = new ProfilerMarker("LocalBattleSource.Copy");

        private readonly BattleRunner _runner;
        private readonly BehaviorTreeFactory _trees;
        private float _accumulator;
        // The thread that steps: the player input of its step.
        private bool _stepInput;

        // The worker. Main thread only: the frame's steps and input until Post, the place of the stepped and the shown
        // ticks, and the disposal. The worker touches the battle, _sink, the posted values, the copies and the pool only
        // while _busy; the main thread touches them only while it is not.
        private readonly Thread _thread;
        private readonly PilotThread _pilotThread;
        private readonly object _lock = new object();
        private readonly Queue<BattleSnapshot> _published = new Queue<BattleSnapshot>();
        private readonly Stack<BattleSnapshot> _pool = new Stack<BattleSnapshot>();
        private IBattleSink _sink;
        private int _batchSteps;
        private bool _batchInput;
        private float _alpha;
        private float _shownAlpha;
        private int _postedSteps;
        private bool _postedInput;
        private volatile bool _busy;
        private bool _stopping;
        private bool _disposed;
        // Main thread: Join runs an OnMainThread call.
        private bool _inCall;
        private volatile Exception _error;
        private bool _errorReported;
        // One OnMainThread call at a time: the worker waits for its result.
        private Func<object> _call;
        private object _callResult;
        private ExceptionDispatchInfo _callError;
        private bool _callDone;
    }
}
