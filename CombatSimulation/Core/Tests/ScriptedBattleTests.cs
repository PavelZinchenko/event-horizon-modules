using System;
using CombatSimulation.Modes;
using NUnit.Framework;

namespace CombatSimulation.Core.Tests
{
    // Acceptance: a scripted battle on the production core rules, without Unity.
    public class ScriptedBattleTests
    {
        [Test]
        [SetCulture("en-US")]
        [DotNetOnly("The pinned digest differs by float rounding.")]
        public void AuthorityChangePreservesSinglePlayerLog()
        {
            var battle = ScriptedBattle.RunToResult(ScriptedBattle.Setup());
            var text = string.Join("\n", battle.Log);
            using var sha = System.Security.Cryptography.SHA256.Create();
            var digest = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).Replace("-", "");
            TestContext.WriteLine($"Baseline: {battle.Log.Count} lines, SHA256 {digest}");
            Assert.AreEqual("7547C7E6FC452F2151534FCAFBC0D64197A9437C82F21533D52448D08F99F9CF", digest);
        }

        [Test]
        public void ExplicitAllLocalOwnersMatchDefaultAndProduceOnlyCommittedEvents()
        {
            var setup = ScriptedBattle.Setup();
            var explicitSetup = new BattleSetup(setup.BattleId, setup.MatchSeed, setup.Units, setup.Width,
                setup.Height, rules: setup.Rules, localOwners: new[] { 0 });
            var battle = new ScriptedBattle(explicitSetup, record: true, retreat: true);
            while (!battle.IsCompleted && battle.Runner.Tick < ScriptedBattle.MaxTicks)
            {
                battle.Step();
                foreach (var item in battle.Runner.Snapshot.Events)
                    Assert.AreEqual(BattleEventAuthority.Committed, item.Authority);
                Assert.AreEqual(0, battle.Runner.Snapshot.OutgoingHits.Length);
                Assert.AreEqual(0, battle.Runner.Snapshot.OutgoingOperations.Length);
                Assert.AreEqual(0, battle.Runner.Snapshot.AppliedOperations.Length);
            }
            AssertSameLog(ScriptedBattle.RunToResult(setup), battle, "explicit all-local");
        }

        // The ship and drone pilots think on the pilot thread while the next tick steps; their frames apply at the same
        // ticks, so the log is the same.
        [Test]
        public void PipelinedPilotsGiveTheSameLog()
        {
            var setup = ScriptedBattle.Setup();
            using var worker = new CombatSimulation.Runtime.PilotThread();
            var battle = new ScriptedBattle(setup, record: true, retreat: true, pilotWorker: worker);
            while (!battle.IsCompleted && battle.Runner.Tick < ScriptedBattle.MaxTicks) battle.Step();
            AssertSameLog(ScriptedBattle.RunToResult(setup), battle, "pipelined");
        }

        [Test]
        public void TwoFleetsWithReservesFightToAResult()
        {
            var battle = ScriptedBattle.RunToResult(ScriptedBattle.Setup());
            TestContext.WriteLine(battle.Report());

            var snapshot = battle.Runner.Snapshot;
            Assert.IsTrue(snapshot.IsCompleted, $"No result after {ScriptedBattle.MaxTicks} ticks.");
            Assert.AreEqual(BattleOutcome.Victory, snapshot.Result.Outcome);
            Assert.AreEqual(BattleEndReason.Elimination, snapshot.Result.Reason);
            var events = snapshot.Events;
            var last = events.Length - 1;
            while (last > 0 && ScriptedBattle.IsViewOnly(events[last].Kind)) --last;
            Assert.AreEqual(BattleEventKind.Result, events[last].Kind, "The result is the last event before the damage events.");

            var loser = 1 - snapshot.Result.WinningSide;
            var winnerAlive = 0;
            foreach (var slot in snapshot.Units)
            {
                if (slot.Side == loser) Assert.AreEqual(UnitStatus.Destroyed, slot.Status, $"Slot {slot.UnitId}");
                else if (slot.Status != UnitStatus.Destroyed) ++winnerAlive;
            }
            Assert.Greater(winnerAlive, 0);

            Assert.GreaterOrEqual(battle.RosterDeaths, 3, "Every slot of the losing side died.");
            Assert.Greater(battle.Retreats, 0);
            Assert.Greater(battle.Redeployments, 0);
            Assert.Greater(battle.ShipSpawns, 4, "Reserves deployed.");
            Assert.Greater(battle.DroneSpawns, 0);
            Assert.Greater(battle.BoltSpawns, 0);
            Assert.Greater(battle.MissileSpawns, 0);
            Assert.Greater(battle.BeamSpawns, 0);
            Assert.Greater(battle.BeamHits, 0);
            Assert.Greater(battle.Hits, 0);
            Assert.Greater(battle.Disarms, 0);
        }

        // Run 1 alone; runs 2 and 3 interleaved in one process, so shared static state would show.
        [Test]
        public void ThreeRunsGiveTheSameEventLog()
        {
            var first = ScriptedBattle.RunToResult(ScriptedBattle.Setup());

            var second = new ScriptedBattle(ScriptedBattle.Setup(), record: true, retreat: true);
            var third = new ScriptedBattle(ScriptedBattle.Setup(), record: true, retreat: true);
            while (!(second.IsCompleted && third.IsCompleted) && second.Runner.Tick < ScriptedBattle.MaxTicks)
            {
                if (!second.IsCompleted) second.Step();
                if (!third.IsCompleted) third.Step();
            }

            Assert.Greater(first.Log.Count, 1000);
            AssertSameLog(first, second, "second");
            AssertSameLog(first, third, "third");
        }

        [Test]
        public void FullFleetStepAllocatesNothingAfterWarmUp()
        {
            // Durable ships: no deaths and no retreats, so no pilot is created and no command is rejected in the window.
            // Large energy pools keep every device firing.
            // Buffers grow until the first salvo peaks (about tick 510), so the warm-up is 1500 ticks.
            var battle = new ScriptedBattle(ScriptedBattle.Setup(armor: 1e6f, energy: 1e6f, maxActiveShipsPerSide: 3),
                record: false, retreat: false);
            for (var i = 0; i < 1500; ++i) battle.Step();

            // NUnit asserts allocate, so the loop only counts.
            int bolts = 0, missiles = 0, hits = 0, beamHits = 0, zaps = 0, drones = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 3000; ++i)
            {
                battle.Step();
                var snapshot = battle.Runner.Snapshot;
                foreach (var ship in snapshot.Ships)
                    if (ship.IsDrone) ++drones;
                foreach (var item in snapshot.Events)
                {
                    if (item.Kind == BattleEventKind.Spawn && item.IsBullet && !item.IsBeam)
                    {
                        if (item.BulletDefinition.IsMissile) ++missiles;
                        else ++bolts;
                    }
                    else if (item.Kind == BattleEventKind.Disarm) ++zaps;
                    else if (item.Kind == BattleEventKind.Hit)
                    {
                        ++hits;
                        if (item.DeviceIndex >= 0) ++zaps;
                        foreach (var bullet in snapshot.Bullets)
                            if (bullet.IsBeam && bullet.Id == item.AttackerId) ++beamHits;
                    }
                }
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            TestContext.WriteLine($"Window: {bolts} bolts, {missiles} missiles, {hits} hits ({beamHits} beam), {zaps} point-defense zaps, {drones / 3000} drones, {allocated} B");
            Assert.IsFalse(battle.IsCompleted);
            Assert.Greater(bolts, 0);
            Assert.Greater(missiles, 0);
            Assert.Greater(hits, 0);
            Assert.Greater(beamHits, 0);
            Assert.Greater(zaps, 0, "Point defense disarmed a missile or hit a drone.");
            Assert.Greater(drones, 0);
            Assert.AreEqual(0L, allocated);
        }

        // A measurement, not a budget: the performance gate decides.
        [Test]
        [DotNetOnly("GC.GetAllocatedBytesForCurrentThread reads 0, so every element size is 0.")]
        public void SnapshotSizeIsMeasured()
        {
            var battle = ScriptedBattle.RunToResult(ScriptedBattle.Setup());
            const int r2Bullets = 2000, r2Ships = 130;
            var r2 = (long)r2Bullets * SnapshotSizes.Bullet + (long)r2Ships * SnapshotSizes.Ship;

            TestContext.WriteLine($"Element sizes: ShipState {SnapshotSizes.Ship} B, BulletState {SnapshotSizes.Bullet} B, " +
                $"UnitState {SnapshotSizes.Unit} B, BattleEvent {SnapshotSizes.Event} B, DeviceState {SnapshotSizes.Device} B");
            TestContext.WriteLine($"Scripted battle: peak {battle.MaxShips} ships, {battle.MaxBullets} bullets; " +
                $"mean {battle.SnapshotBytesTotal / battle.Ticks} B, max {battle.SnapshotBytesMax} B per tick");
            TestContext.WriteLine($"R2 ({r2Bullets} bullets, {r2Ships} ships): {r2} B per tick, without roster and events");

            Assert.Greater(SnapshotSizes.Ship, 0);
            Assert.Greater(SnapshotSizes.Bullet, 0);
            Assert.Greater(SnapshotSizes.Unit, 0);
            Assert.Greater(SnapshotSizes.Event, 0);
            Assert.Greater(SnapshotSizes.Device, 0);
            Assert.Greater(battle.SnapshotBytesMax, 0L);
        }

        private static void AssertSameLog(ScriptedBattle expected, ScriptedBattle actual, string name)
        {
            var count = Math.Min(expected.Log.Count, actual.Log.Count);
            for (var i = 0; i < count; ++i)
                if (expected.Log[i] != actual.Log[i])
                    Assert.Fail($"The {name} run differs at line {i}: expected '{expected.Log[i]}', got '{actual.Log[i]}'.");
            Assert.AreEqual(expected.Log.Count, actual.Log.Count, $"The {name} run has a different length.");
        }
    }
}
