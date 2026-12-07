using System;
using System.Collections.Generic;
using CombatSimulation.Core;
using GameDiagnostics;

namespace CombatSimulation.Runtime
{
    // Drives one battle: submits commands with unique command IDs, steps the core and runs pilots.
    // Pilots run synchronously after each step in locked mode, so a pilot is never late.
    // Free-running mode waits for the worker thread.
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

        public void Step()
        {
            StepMarker.Begin();
            _battle.Step();
            StepMarker.End();

            var snapshot = _battle.Snapshot;
            UpdateRegistrations(snapshot);
            // With ContinueAfterResult the pilots keep thinking after the result.
            if (_battle.IsStopped) return;

            PilotsMarker.Begin();
            RunPilots(snapshot);
            PilotsMarker.End();
        }

        private void RunPilots(BattleSnapshot snapshot)
        {
            for (var i = 0; i < _pilots.Count; ++i)
            {
                var registration = _pilots[i];
                if (snapshot.Tick % registration.Schedule.Period != registration.Offset) continue;
                if (!snapshot.TryGetShip(registration.EntityId, out var ship)) continue;
                if (!registration.Pilot.Think(snapshot, ship, out var controls)) continue;

                var target = snapshot.Tick + registration.Schedule.Delay;
                if (_inputSink != null) _inputSink(registration.EntityId, target, controls);
                else
                {
                    ApplyControls(registration.EntityId, target, controls);
                    if (controls.SelfDestruct) SelfDestruct(registration.EntityId, target);
                }

                // Ship commands of the local owner, in the input stream's tick; a network session sends their effects.
                if (controls.ChangesAllegiance) ChangeAllegiance(registration.EntityId, controls.Allegiance, target);
                if (controls.Vanish) Vanish(registration.EntityId, target);
            }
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

        private readonly Battle _battle;
        private readonly IPilotProvider _provider;
        private readonly Action<EntityId, long, PilotControls> _inputSink;
        private readonly List<Registration> _pilots = new List<Registration>();
        private ulong _nextCommandId = 1;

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
