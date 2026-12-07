using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace CombatSimulation.Runtime
{
    // A pilot worker on its own thread: one job at a time, a wake-up per job. The thread hooks run on the thread
    // itself, at its start and its end (the profiler registers threads there).
    public sealed class PilotThread : IPilotWorker, IDisposable
    {
        public PilotThread(Action threadStart = null, Action threadEnd = null)
        {
            _threadStart = threadStart;
            _threadEnd = threadEnd;
            _thread = new Thread(Work) { IsBackground = true, Name = "Combat pilots", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public void Start(Action job)
        {
            if (job == null) throw new ArgumentNullException(nameof(job));
            lock (_lock)
            {
                if (_stopping) throw new ObjectDisposedException(nameof(PilotThread));
                if (_job != null || _started) throw new InvalidOperationException("A pilot job is already running.");
                _job = job;
                _started = true;
                Monitor.PulseAll(_lock);
            }
        }

        public void Wait()
        {
            ExceptionDispatchInfo error;
            lock (_lock)
            {
                if (!_started) return;
                while (_job != null)
                    Monitor.Wait(_lock);
                _started = false;
                error = _error;
                _error = null;
            }

            error?.Throw();
        }

        // Waits for the job; its exception is dropped.
        public void Dispose()
        {
            lock (_lock)
            {
                if (_stopping) return;
                while (_job != null)
                    Monitor.Wait(_lock);
                _stopping = true;
                Monitor.PulseAll(_lock);
            }

            _thread.Join();
        }

        private void Work()
        {
            _threadStart?.Invoke();
            try
            {
                while (true)
                {
                    Action job;
                    lock (_lock)
                    {
                        while (_job == null && !_stopping)
                            Monitor.Wait(_lock);
                        if (_job == null)
                            return;
                        job = _job;
                    }

                    ExceptionDispatchInfo error = null;
                    try
                    {
                        job();
                    }
                    catch (Exception exception)
                    {
                        error = ExceptionDispatchInfo.Capture(exception);
                    }

                    lock (_lock)
                    {
                        _error = error;
                        _job = null;
                        Monitor.PulseAll(_lock);
                    }
                }
            }
            finally
            {
                _threadEnd?.Invoke();
            }
        }

        private readonly Thread _thread;
        private readonly Action _threadStart;
        private readonly Action _threadEnd;
        private readonly object _lock = new object();
        // The job runs while set; started until Wait has seen it end.
        private Action _job;
        private bool _started;
        private bool _stopping;
        private ExceptionDispatchInfo _error;
    }
}
