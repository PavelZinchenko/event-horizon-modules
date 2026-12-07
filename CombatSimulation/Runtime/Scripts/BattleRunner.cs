using System;
using System.Collections.Generic;
using CombatSimulation.Core;
using GameDiagnostics;

namespace CombatSimulation.Runtime
{
    // Drives one battle: submits commands with unique command IDs, steps the core and runs pilots.
    // Pilots run synchronously after each step in locked mode, so a pilot is never late.
    // Pipelined mode (UsePilotWorker): a pilot with a delay of two or more ticks thinks on the pilot worker while the
    // next tick steps, and its frame is submitted after that step, still before its target tick. So no pilot is late
    // there either.
    public sealed class BattleRunner
    {
        public BattleRunner(BattleSetup setup, IPilotProvider pilots)
            : this(setup, pilots, null) { }

        internal BattleRunner(BattleSetup setup, IPilotProvider pilots, Action<EntityId, long, PilotControls> inputSink)
        {
            _battle = new Battle(setup);
            _provider = pilots ?? throw new ArgumentNullException(nameof(pilots));
            _inputSink = inputSink;
        }

        internal Battle Battle => _battle;
        public IBattleObserver Observer { get => _battle.Observer; set => _battle.Observer = value; }
        internal bool ApplyControls(EntityId entityId, long tick, in PilotControls controls) =>
            _battle.Submit(ControlFrame.Create(BattleId, _nextCommandId++, tick, entityId,
                controls.HasCourse ? controls.Course : (float?)null, controls.Throttle, controls.Systems, controls.TurretTarget, controls.TurretTargetSystems, controls.SearchTurretSystems));

        public BattleId BattleId => _battle.BattleId;

        // The next tick to execute.
        public long Tick => _battle.Tick;

        public bool IsCompleted => _battle.IsCompleted;
        public BattleSnapshot Snapshot => _battle.Snapshot;

        public bool Deploy(UnitId rosterId, long targetTick) =>
            _battle.Submit(UnitCommand.Deploy(BattleId, _nextCommandId++, targetTick, rosterId));

        public bool Retreat(EntityId entityId, long targetTick) =>
            _battle.Submit(UnitCommand.Retreat(BattleId, _nextCommandId++, targetTick, entityId));

        public bool SelfDestruct(EntityId entityId, long targetTick) =>
            _battle.Submit(new SelfDestructCommand(BattleId, _nextCommandId++, targetTick, entityId));

        public bool Vanish(EntityId entityId, long targetTick) =>
            _battle.Submit(ShipCommand.Vanish(BattleId, _nextCommandId++, targetTick, entityId));

        public bool ChangeAllegiance(EntityId entityId, Allegiance allegiance, long targetTick) =>
            _battle.Submit(ShipCommand.ChangeAllegiance(BattleId, _nextCommandId++, targetTick, entityId, allegiance));

        public bool Surrender(int side, long targetTick) =>
            _battle.Submit(UnitCommand.Surrender(BattleId, _nextCommandId++, targetTick, side));

        public bool KillAll(int requestingSide, long targetTick) =>
            _battle.Submit(UnitCommand.KillAll(BattleId, _nextCommandId++, targetTick, requestingSide));

        // An input for the battle mode (ModeCommand); the mode defines the kind and the arguments.
        public bool SubmitModeCommand(int kind, long targetTick, long argument0 = 0, long argument1 = 0) =>
            _battle.Submit(new ModeCommand(BattleId, _nextCommandId++, targetTick, kind, argument0, argument1));

        // Battle continuity, local battles only.
        public bool Ceasefire(bool enabled, long targetTick) =>
            _battle.Submit(BattleCommand.Ceasefire(BattleId, _nextCommandId++, targetTick, enabled));

        public bool ChangeRules(IBattleRules rules, long targetTick) =>
            _battle.Submit(BattleCommand.ChangeRules(BattleId, _nextCommandId++, targetTick, rules));

        // The battle has a result and steps no more; with BattleSetup.ContinueAfterResult it steps after the result.
        public bool IsStopped => _battle.IsStopped;

        // Called on the stepping thread after each step's spawns and removals, before its pilots think. No pilot
        // thinks meanwhile, so it may change what the pilots share. Not after the step that stops the battle.
        public Action<BattleSnapshot> BeforePilots { get; set; }

        // Pipelined mode, before the first step. The pilot job reads the snapshot of the last step, which stays intact
        // until the step after the next; the next step waits for the job before it changes the pilots. The owner
        // waits for the worker before it drops the battle. Pilots of one schedule delay never think at the same time,
        // but pilots with a delay of one think on the stepping thread, before the job: their order within a snapshot
        // differs from locked mode.
        public void UsePilotWorker(IPilotWorker worker)
        {
            if (_worker != null) throw new InvalidOperationException("The runner already has a pilot worker.");
            _worker = worker ?? throw new ArgumentNullException(nameof(worker));
            _job = RunJob;
        }

        public void Step()
        {
            StepMarker.Begin();
            _battle.Step();
            StepMarker.End();

            var snapshot = _battle.Snapshot;
            if (_worker != null) FinishJob();
            UpdateRegistrations(snapshot);
            // With ContinueAfterResult the pilots keep thinking after the result.
            if (_battle.IsStopped) return;

            BeforePilots?.Invoke(snapshot);
            PilotsMarker.Begin();
            RunPilots(snapshot);
            PilotsMarker.End();
        }

        // Locked mode: every pilot here. Pipelined mode: the pilots with a delay of one here, the others on the worker.
        private void RunPilots(BattleSnapshot snapshot)
        {
            var job = false;
            for (var i = 0; i < _pilots.Count; ++i)
            {
                var registration = _pilots[i];
                if (snapshot.Tick % registration.Schedule.Period != registration.Offset) continue;
                if (_worker != null && registration.Schedule.Delay > 1)
                {
                    job = true;
                    continue;
                }

                if (Think(snapshot, registration, out var controls))
                    Submit(registration.EntityId, snapshot.Tick + registration.Schedule.Delay, controls);
            }

            if (!job) return;
            _jobSnapshot = snapshot;
            _worker.Start(_job);
        }

        // The pilot worker: the pilots with a delay of two or more. Their frames wait for the next step.
        private void RunJob()
        {
            JobMarker.Begin();
            try
            {
                var snapshot = _jobSnapshot;
                for (var i = 0; i < _pilots.Count; ++i)
                {
                    var registration = _pilots[i];
                    if (registration.Schedule.Delay < 2 || snapshot.Tick % registration.Schedule.Period != registration.Offset) continue;
                    if (Think(snapshot, registration, out var controls))
                        _jobFrames.Add(new JobFrame(registration.EntityId, snapshot.Tick + registration.Schedule.Delay, controls));
                }
            }
            finally
            {
                JobMarker.End();
            }
        }

        // After the step that ran beside the job: its frames target this step's next tick or later. A stopped battle
        // accepts no commands, so they are dropped.
        private void FinishJob()
        {
            if (_jobSnapshot == null) return;

            WaitMarker.Begin();
            try
            {
                _worker.Wait();
            }
            finally
            {
                WaitMarker.End();
                _jobSnapshot = null;
            }

            if (!_battle.IsStopped)
                foreach (var frame in _jobFrames)
                    Submit(frame.EntityId, frame.TargetTick, frame.Controls);
            _jobFrames.Clear();
        }

        private static bool Think(BattleSnapshot snapshot, in Registration registration, out PilotControls controls)
        {
            if (snapshot.TryGetShip(registration.EntityId, out var ship))
                return registration.Pilot.Think(snapshot, ship, out controls);

            controls = default;
            return false;
        }

        private void Submit(EntityId entityId, long target, in PilotControls controls)
        {
            if (_inputSink != null) _inputSink(entityId, target, controls);
            else
            {
                ApplyControls(entityId, target, controls);
                if (controls.SelfDestruct) SelfDestruct(entityId, target);
            }

            // Ship commands of the local owner, in the input stream's tick; a network session sends their effects.
            if (controls.ChangesAllegiance) ChangeAllegiance(entityId, controls.Allegiance, target);
            if (controls.Vanish) Vanish(entityId, target);
        }

        // Spawn events add pilots in event order; removal events drop them.
        private void UpdateRegistrations(BattleSnapshot snapshot)
        {
            var events = snapshot.Events;
            for (var i = 0; i < events.Length; ++i)
            {
                var item = events[i];

                // Bullets have no pilots.
                if (item.IsBullet) continue;

                if (item.Kind == BattleEventKind.Removal)
                {
                    for (var j = 0; j < _pilots.Count; ++j)
                    {
                        if (_pilots[j].EntityId != item.EntityId) continue;
                        _pilots.RemoveAt(j);
                        break;
                    }
                }
                else if (item.Kind == BattleEventKind.Spawn && snapshot.TryGetShip(item.EntityId, out var ship))
                {
                    // A decoy has no pilot.
                    if (!_battle.Setup.IsLocalOwner(ship.Owner) || ship.IsDecoy) continue;
                    var pilot = _provider.CreatePilot(snapshot, ship, out var schedule);
                    if (pilot == null) continue;
                    if (schedule.Period < 1)
                        throw new InvalidOperationException($"Pilot provider returned no schedule for entity {item.EntityId}.");
                    _pilots.Add(new Registration(item.EntityId, pilot, schedule, schedule.OffsetOf(item.EntityId)));
                }
            }
        }

        private static readonly ProfilerMarker StepMarker = new ProfilerMarker("BattleRunner.Step");
        private static readonly ProfilerMarker PilotsMarker = new ProfilerMarker("BattleRunner.Pilots");
        private static readonly ProfilerMarker JobMarker = new ProfilerMarker("BattleRunner.PilotJob");
        private static readonly ProfilerMarker WaitMarker = new ProfilerMarker("BattleRunner.WaitPilots");

        private readonly Battle _battle;
        private readonly IPilotProvider _provider;
        private readonly Action<EntityId, long, PilotControls> _inputSink;
        private readonly List<Registration> _pilots = new List<Registration>();
        private ulong _nextCommandId = 1;

        // Pipelined mode. The job's snapshot is set while a job runs or waits for FinishJob; the job alone writes the
        // frames until then.
        private IPilotWorker _worker;
        private Action _job;
        private BattleSnapshot _jobSnapshot;
        private readonly List<JobFrame> _jobFrames = new List<JobFrame>();

        private readonly struct JobFrame
        {
            public readonly EntityId EntityId;
            public readonly long TargetTick;
            public readonly PilotControls Controls;

            public JobFrame(EntityId entityId, long targetTick, in PilotControls controls)
            {
                EntityId = entityId;
                TargetTick = targetTick;
                Controls = controls;
            }
        }

        private readonly struct Registration
        {
            public readonly EntityId EntityId;
            public readonly IPilot Pilot;
            public readonly PilotSchedule Schedule;
            public readonly int Offset;

            public Registration(EntityId entityId, IPilot pilot, PilotSchedule schedule, int offset)
            {
                EntityId = entityId;
                Pilot = pilot;
                Schedule = schedule;
                Offset = offset;
            }
        }
    }
}
