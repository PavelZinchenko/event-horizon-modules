using System;
using System.Collections.Generic;
using CombatSimulation.Physics;

namespace CombatSimulation.Core
{
    // Owner corrections and predicted damage. The owner writes the end-of-tick state of its ships and drones; the
    // receiver re-runs the movement from the owner's state, and moves resources and point-defense timers to the
    // owner's. Damage this device sends to a remote ship is applied to the copy at once and replayed after each
    // correction until the target owner acknowledges it.
    internal sealed partial class BattleNetwork
    {
        internal void WriteCorrections(int owner, int peerOwner, CorrectionBatch batch)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            if (!Setup.IsLocalOwner(owner)) throw new ArgumentException("The owner is not local.", nameof(owner));
            if (!IsRemoteOwner(peerOwner)) throw new ArgumentException("The peer is not a remote owner.", nameof(peerOwner));
            if (Tick == 0) throw new InvalidOperationException("The battle has no completed tick.");

            batch.Begin(BattleId, owner, Tick - 1, AppliedHitSequence(peerOwner));
            for (var i = 0; i < _world.ShipEntryCount; ++i)
            {
                var ship = _world.GetShipEntry(i);
                // A decoy's pose travels with the missiles.
                if (ship == null || ship.Owner != owner || ship.IsDecoy) continue;

                for (var d = 0; d < ship.DeviceCount; ++d)
                    if (ship.GetDevice(d) is PointDefenseDevice pointDefense) batch.AddTimers(pointDefense.Export(Tick - 1));
                batch.CommitBody(ship.Id, _world.ReadSpawnPose(ship), ResourceLevel.Of(ship.Armor, true),
                    ResourceLevel.Of(ship.Shield, false), ResourceLevel.Of(ship.Energy, false));
            }
            WriteMissileCorrections(owner, peerOwner, batch);
        }

        // Every live homing projectile of the owner, highest priority first. A missile never corrected comes first (the
        // early correction after spawn), older first. Otherwise the priority is the ticks since its last correction
        // times its weight: NearWeight within one second of flight of a ship of the peer, or inside the peer's
        // point-defense range; 1 elsewhere. Equal weights give round-robin.
        private void WriteMissileCorrections(int owner, int peerOwner, CorrectionBatch batch)
        {
            var tick = Tick - 1;
            for (var i = 0; i < _world.Bullets.Capacity; ++i)
            {
                if (!_world.Bullets.IsAlive(i)) continue;
                ref readonly var bullet = ref _world.Bullets[i];
                if (bullet.Owner != owner || bullet.IsBeam || !bullet.Definition.IsHoming ||
                    bullet.PendingRemoval != RemovalReason.None) continue;
                var position = Physics.GetBulletPosition(bullet.Body);
                var rotation = Physics.GetBulletRotation(bullet.Body);
                var velocity = Physics.GetBulletVelocity(bullet.Body);
                var fullSpeed = (velocity - bullet.Speed * new Vec2(rotation.C, rotation.S)).Length <= FullSpeedTolerance;
                var priority = !bullet.Corrected ? EarlyPriority + (tick - bullet.SpawnTick)
                    : (tick - bullet.CorrectedTick) * (IsNearPeer(peerOwner, position, bullet.Definition) ? NearWeight : 1f);
                batch.AddMissile(new MissileCorrection(bullet.Id, position, rotation.Angle, !fullSpeed, velocity, priority));
            }
            _world.RepairBots.WriteCorrections(owner, batch);
            _world.Decoys.WriteCorrections(owner, batch);
            batch.SortMissiles();
        }

        private bool IsNearPeer(int peerOwner, Vec2 position, BulletDefinition definition)
        {
            var reach = definition.Speed * NearSeconds;
            for (var i = 0; i < _world.ShipEntryCount; ++i)
            {
                var ship = _world.GetShipEntry(i);
                if (ship == null || ship.Owner != peerOwner) continue;
                var distance = Physics.Torus.Delta(position, Physics.GetPosition(ship.Body)).Length - ship.Definition.HullRadius;
                if (distance <= reach) return true;
                for (var d = 0; d < ship.DeviceCount; ++d)
                    if (ship.GetDevice(d) is PointDefenseDevice pointDefense &&
                        distance <= pointDefense.Definition.Radius + definition.Radius) return true;
            }
            return false;
        }

        // Runtime calls this for each missile it sent from a batch for tick.
        internal void MissileCorrectionSent(EntityId id, long tick)
        {
            var bot = _world.RepairBots.Find(id);
            if (bot != null) { bot.LastSentTick = tick; return; }
            if (_world.Decoys.CorrectionSent(id, tick)) return;
            if (!_world.Entities.TryGet(id, out var handle) || !_world.Bullets.TryGet(handle, out var index)) return;
            ref var bullet = ref _world.Bullets[index];
            bullet.Corrected = true;
            bullet.CorrectedTick = tick;
        }

        // Placeholders, not yet tuned on a playable scene.
        internal const float NearWeight = 4f, NearSeconds = 1f;
        // An early correction outranks every periodic one that waited under 250,000 ticks at NearWeight (83 minutes).
        // Spawn ages up to 2^24 ticks stay exact in a float above it.
        private const float EarlyPriority = 1e6f;
        // Velocity within this of Speed along the heading is not sent: about 0.3 mm of error per tick.
        internal const float FullSpeedTolerance = 1f / 64f;

        internal int Submit(int senderOwner, CorrectionBatch batch)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            if (batch.BattleId != BattleId || batch.Owner != senderOwner || !IsRemoteOwner(senderOwner) ||
                batch.Tick < 0 || batch.Tick == long.MaxValue) return 0;

            var held = 0;
            foreach (var body in batch.Bodies)
            {
                var ship = _world.FindShip(body.EntityId);
                if (ship == null || ship.Owner != senderOwner || !ValidCorrection(ship, batch, body)) continue;
                if (batch.Tick <= ship.LastCorrectionTick || (ship.Correction.IsSet && batch.Tick <= ship.Correction.Tick))
                    continue;
                ship.Correction.Store(batch.Tick, batch.AppliedHitSequence, body, batch.GetTimers(body));
                ++held;
            }
            foreach (var missile in batch.Missiles)
            {
                var bot = _world.RepairBots.Find(missile.EntityId);
                if (bot != null)
                {
                    if (_world.RepairBots.HoldCorrection(bot, senderOwner, batch.Tick, missile)) ++held;
                    continue;
                }
                if (_world.Decoys.TryHoldCorrection(senderOwner, batch.Tick, missile, out var decoyHeld))
                {
                    if (decoyHeld) ++held;
                    continue;
                }
                if (!_world.Entities.TryGet(missile.EntityId, out var handle) || !_world.Bullets.TryGet(handle, out var index)) continue;
                ref var bullet = ref _world.Bullets[index];
                if (bullet.Owner != senderOwner || bullet.IsBeam || !bullet.Definition.IsHoming || !ValidMissile(missile) ||
                    batch.Tick < bullet.SpawnTick || (bullet.Corrected && batch.Tick <= bullet.CorrectedTick) ||
                    (bullet.HasCorrection && batch.Tick <= bullet.CorrectionTick)) continue;
                bullet.HasCorrection = true;
                bullet.CorrectionTick = batch.Tick;
                bullet.Correction = missile;
                ++held;
            }
            return held;
        }

        private static bool ValidMissile(in MissileCorrection missile) => Finite(missile.Position.X) &&
            Finite(missile.Position.Y) && Finite(missile.Angle) && Finite(missile.Velocity.X) && Finite(missile.Velocity.Y);

        private static bool ValidCorrection(ShipEntity ship, CorrectionBatch batch, in BodyCorrection body)
        {
            if (body.TimerCount != ship.Definition.PointDefenseCount || !ValidPose(body.Motion) ||
                !body.Armor.IsValidFor(ship.Armor) || !body.Shield.IsValidFor(ship.Shield) ||
                !body.Energy.IsValidFor(ship.Energy)) return false;
            var timers = batch.GetTimers(body);
            var next = 0;
            for (var d = 0; d < ship.DeviceCount; ++d)
                if (ship.GetDevice(d) is PointDefenseDevice pointDefense && !pointDefense.IsValid(timers[next++])) return false;
            return true;
        }

        // Stage 1, after received operations and before commands.
        internal void ApplyCorrections()
        {
            if (!Setup.HasRemoteOwners) return;
            _world.RepairBots.ApplyCorrections();
            _world.Decoys.ApplyCorrections();
            for (var i = 0; i < _world.ShipEntryCount; ++i)
            {
                var ship = _world.GetShipEntry(i);
                if (ship == null || !ship.Correction.IsSet || ship.Correction.Tick >= Tick) continue;
                ApplyCorrection(ship, ship.Correction);
                ship.Correction.IsSet = false;
            }
            for (var i = 0; i < _world.Bullets.Capacity; ++i)
            {
                if (!_world.Bullets.IsAlive(i)) continue;
                ref var bullet = ref _world.Bullets[i];
                if (!bullet.HasCorrection || bullet.CorrectionTick >= Tick) continue;
                ApplyMissileCorrection(ref bullet);
                bullet.HasCorrection = false;
            }
        }

        // By replacement: the owner's state at its tick, then the homing steering re-run to the last completed tick
        // toward the target's present position. No history, so nothing to overshoot. No event: only the motion changes.
        private void ApplyMissileCorrection(ref BulletEntity bullet)
        {
            var correction = bullet.Correction;
            var before = Physics.GetBulletPosition(bullet.Body);
            var angleBefore = Physics.GetBulletRotation(bullet.Body).Angle;
            var position = Physics.Torus.Wrap(correction.Position);
            var angle = correction.Angle;
            var velocity = correction.HasVelocity ? correction.Velocity
                : bullet.Speed * new Vec2((float)Math.Cos(angle), (float)Math.Sin(angle));
            HomingSteering.Advance(_battle, bullet, (int)Math.Min(int.MaxValue, Tick - 1 - bullet.CorrectionTick),
                ref position, ref angle, ref velocity);
            Physics.SetBulletPose(bullet.Body, position, angle);
            Physics.SetBulletVelocity(bullet.Body, velocity);
            bullet.Corrected = true;
            bullet.CorrectedTick = bullet.CorrectionTick;
            _battle.Observer?.Correction(new CorrectionObservation(bullet, bullet.CorrectionTick, Tick,
                Physics.Torus.Delta(before, position), Battle.WrapAngle(angle - angleBefore)));
        }

        private void ApplyCorrection(ShipEntity ship, PendingCorrection correction)
        {
            var tick = correction.Tick;
            ref readonly var body = ref correction.Body;
            var armorBefore = ship.Armor.Value;
            var shieldBefore = ship.Shield.Value;
            var hasHistory = ship.TryGetBodySample(tick, out var sample);
            var positionError = hasHistory ? Physics.Torus.Delta(sample.Position, body.Motion.Position) : Vec2.Zero;
            var angleError = hasHistory ? Battle.WrapAngle(body.Motion.Angle - sample.Angle) : 0f;

            // Movement: the error at the owner's tick, carried to the present by re-running the motion from both
            // states, then added to the present. Outside the history, the next correction inside it repairs the movement.
            if (hasHistory)
            {
                var error = PropagateError(ship, tick, body.Motion, sample);
                Physics.SetPose(ship.Body, Physics.GetPosition(ship.Body) + error.Position, Physics.GetAngle(ship.Body) + error.Angle);
                Physics.SetLinearVelocity(ship.Body, Physics.GetLinearVelocity(ship.Body) + error.LinearVelocity);
                Physics.SetAngularVelocity(ship.Body, Physics.GetAngularVelocity(ship.Body) + error.AngularVelocity);
            }

            // Gameplay: each resource gets a candidate, the owner's level at its tick recharged through the last
            // completed tick, minus the damage this device sent that the owner had not applied by its tick. The
            // candidate replaces the value only when they differ by more than one level. The delay always follows.
            var elapsed = (Tick - 1 - tick) * Battle.TickDuration;
            var armor = Candidate(ship.Armor, body.Armor, elapsed);
            var shield = Candidate(ship.Shield, body.Shield, elapsed);
            var energy = Candidate(ship.Energy, body.Energy, elapsed);
            for (var t = tick + 1; t < Tick && !(IsSettled(armor) && IsSettled(shield) && IsSettled(energy)); ++t)
            {
                armor.Update(Battle.TickDuration);
                shield.Update(Battle.TickDuration);
                energy.Update(Battle.TickDuration);
            }
            if (ReplayPredictedDamage(ship.Id, tick, correction.AppliedHitSequence))
                _battle.ApplyShieldFirst(ref shield, ref armor, ref energy, _replayDamage, _replayEffects, ship.Definition,
                    ship.ResistanceShare, _replayDamageIgnoringShield);
            Settle(ref ship.Armor, armor);
            Settle(ref ship.Shield, shield);
            Settle(ref ship.Energy, energy);

            var next = 0;
            for (var d = 0; d < ship.DeviceCount; ++d)
                if (ship.GetDevice(d) is PointDefenseDevice pointDefense) pointDefense.Import(tick, correction.Timers[next++]);
            ship.LastCorrectionTick = tick;
            _battle.Observer?.Correction(new CorrectionObservation(ship, tick, Tick, hasHistory, positionError,
                angleError, armorBefore, shieldBefore));
        }

        // A full resource without a delay no longer changes; nor does one that does not recharge.
        private static bool IsSettled(in ResourcePool pool) =>
            pool.DelayRemaining <= 0f && (pool.Value >= pool.Max || pool.RechargeRate == 0f);

        // The owner's level at its tick. Delay flag 0 clears the delay. Flag 1 keeps a running local delay, moved
        // back to the owner's tick, or starts the full delay there; the recharge to the present then advances it.
        private static ResourcePool Candidate(in ResourcePool local, in ResourceLevel level, float elapsed)
        {
            var candidate = local;
            candidate.Value = level.Value(local.Max);
            candidate.DelayRemaining = !level.DelayRunning ? 0f : local.DelayRemaining > 0f
                ? Math.Min(local.RechargeDelay, local.DelayRemaining + elapsed) : local.RechargeDelay;
            return candidate;
        }

        private static void Settle(ref ResourcePool local, in ResourcePool candidate)
        {
            if (Math.Abs(candidate.Value - local.Value) > local.Max / ResourceLevel.Steps) local.Value = candidate.Value;
            local.DelayRemaining = candidate.DelayRemaining;
        }

        // An additive correction misses the error that grows between the owner's tick and the present, for example when
        // owner and copy turn in opposite directions. Both the owner's state and this device's sample at that tick are
        // re-run with the engine input this device applied, through free motion as the solver moves a body without
        // contacts. The difference of the two runs is the error at each later tick. Adding it keeps the contacts and
        // recoil of the copy, which the re-run leaves out. The history moves by the same errors, so the next correction
        // measures only the error that remains.
        private SpawnPose PropagateError(ShipEntity ship, long tick, in SpawnPose owner, in SpawnPose sample)
        {
            var torus = Physics.Torus;
            var substeps = Physics.Settings.Substeps;
            var localCenter = Physics.GetLocalCenter(ship.Body);
            var a = new FreeMotion(owner);
            var b = new FreeMotion(sample);
            var error = a.Minus(b, torus);
            ship.ShiftBodySample(tick, torus, error.Position, error.Angle, error.LinearVelocity, error.AngularVelocity);
            for (var t = tick + 1; t < Tick; ++t)
            {
                var input = ship.GetEngineInput(t);
                a.ApplyEngine(input, Battle.TickDuration);
                b.ApplyEngine(input, Battle.TickDuration);
                error = a.Minus(b, torus);
                ship.ShiftSpawnSample(t, torus, error.Position, error.Angle, error.LinearVelocity);
                a.Integrate(torus, localCenter, substeps, Battle.TickDuration);
                b.Integrate(torus, localCenter, substeps, Battle.TickDuration);
                error = a.Minus(b, torus);
                ship.ShiftBodySample(t, torus, error.Position, error.Angle, error.LinearVelocity, error.AngularVelocity);
            }
            return error;
        }

        // One body's motion without contacts, force or damping: ContactSolver.IntegrateVelocities and
        // IntegratePositions per substep, then PhysicsWorld.FinalizeBodies.
        private struct FreeMotion
        {
            private Vec2 _origin;
            private Rot _rotation;
            private Vec2 _velocity;
            private float _angularVelocity;

            public FreeMotion(in SpawnPose pose)
            {
                _origin = pose.Position;
                _rotation = Rot.FromAngle(pose.Angle);
                _velocity = pose.LinearVelocity;
                _angularVelocity = pose.AngularVelocity;
            }

            public void ApplyEngine(in EngineInput input, float dt) =>
                ShipEngine.Apply(input, _rotation, ref _velocity, ref _angularVelocity, dt);

            public void Integrate(in Torus torus, Vec2 localCenter, int substeps, float dt)
            {
                var h = dt / substeps;
                var center = _origin + _rotation.Rotate(localCenter);
                var deltaRotation = Rot.Identity;
                var deltaPosition = Vec2.Zero;
                for (var i = 0; i < substeps; ++i)
                {
                    if (_angularVelocity != 0f) deltaRotation = Rot.Integrate(deltaRotation, h * _angularVelocity);
                    deltaPosition += h * _velocity;
                }
                var q = Rot.Mul(deltaRotation, _rotation);
                _rotation = Rot.Normalize(q.C, q.S);
                _origin = torus.Wrap(center + deltaPosition - _rotation.Rotate(localCenter));
            }

            // This state minus the other: position on the torus, angle wrapped.
            public SpawnPose Minus(in FreeMotion other, in Torus torus) => new SpawnPose(
                torus.Delta(other._origin, _origin), Battle.WrapAngle(_rotation.Angle - other._rotation.Angle),
                _velocity - other._velocity, _angularVelocity - other._angularVelocity);
        }

        // Stage 14, before the snapshot: the end-of-tick state a correction for this tick describes.
        internal void RecordBodySamples()
        {
            if (!Setup.HasRemoteOwners) return;
            for (var i = 0; i < _world.ShipEntryCount; ++i)
            {
                var ship = _world.GetShipEntry(i);
                if (ship != null && !Setup.IsLocalOwner(ship.Owner)) ship.RecordBodySample(Tick, _world.ReadSpawnPose(ship));
            }
        }

        // Stage 14: this tick's outgoing records join the ledger. A beam end closes its open interval.
        internal void RecordPredictedHits()
        {
            var records = _outgoingHits.Records;
            for (var i = 0; i < records.Count; ++i)
            {
                var hit = records[i];
                // Motion effects follow velocity corrections, never the resource prediction ledger.
                if (hit.TargetIsBullet || hit.Effect == HitEffect.SlowDown || hit.Effect == HitEffect.Roll ||
                    hit.Effect == HitEffect.Teleport || hit.Effect == HitEffect.Devour || hit.IsPushInterval) continue;
                if (hit.ImpactKind != HitImpactKind.DamageOverTime)
                {
                    if (hit.ContactState != HitContactState.End) _predictedHits.Add(new PredictedHit(hit));
                    continue;
                }

                if (hit.ContactState == HitContactState.Start)
                {
                    _predictedHits.Add(new PredictedHit(hit));
                    continue;
                }
                if (hit.ContactState != HitContactState.End) continue;

                for (var j = _predictedHits.Count - 1; j >= 0; --j)
                {
                    var entry = _predictedHits[j];
                    if (entry.EndTick != long.MaxValue || entry.Hit.ImpactKind != HitImpactKind.DamageOverTime ||
                        !entry.Hit.SameContact(hit)) continue;
                    entry.EndTick = hit.Tick;
                    entry.EndSequence = hit.Sequence;
                    _predictedHits[j] = entry;
                    break;
                }
            }
        }

        // The damage to replay on the target after a correction for the owner's tick with acknowledgement ack, by
        // damage type in _replayDamage, and the drains in _replayEffects. False: nothing to replay.
        // A discrete hit replays until acknowledged. A beam replays the ticks shown here, [start, end), minus
        // the ticks the owner had applied by its tick, [start + D, end + D), where D is the shooter's delay.
        private bool ReplayPredictedDamage(EntityId target, long tick, ulong ack)
        {
            Array.Clear(_replayDamage, 0, _replayDamage.Length);
            Array.Clear(_replayDamageIgnoringShield, 0, _replayDamageIgnoringShield.Length);
            _replayEffects = default;
            var any = false;
            var kept = 0;
            for (var i = 0; i < _predictedHits.Count; ++i)
            {
                var entry = _predictedHits[i];
                var keep = true;
                if (entry.Hit.TargetId == target)
                {
                    if (entry.Hit.ImpactKind != HitImpactKind.DamageOverTime)
                    {
                        if (entry.Hit.Sequence > ack) any |= AddReplayDamage(entry.Hit, entry.Hit.Amount);
                        else keep = false;
                    }
                    else
                    {
                        var start = entry.Hit.Tick;
                        var delay = Setup.OwnerDelay(entry.Hit.AttackerOwner);
                        var endKnown = entry.EndSequence <= ack;
                        var shown = Math.Max(0L, Math.Min(entry.EndTick, Tick) - start);
                        var applied = 0L;
                        if (entry.Hit.Sequence <= ack)
                        {
                            var ownerEnd = endKnown ? entry.EndTick + delay : long.MaxValue;
                            applied = Math.Max(0L, Math.Min(tick + 1, ownerEnd) - (start + delay));
                        }
                        // An interval with falloff replays at the falloff of this tick.
                        if (shown > applied)
                            any |= AddReplayDamage(entry.Hit, IntervalDamage(entry.Hit, applied, shown) *
                                (entry.Hit.Falloff ? PredictedFalloff(entry.Hit) : 1f));
                        keep = !(endKnown && tick + 1 >= entry.EndTick + delay);
                    }
                }
                if (keep) _predictedHits[kept++] = entry;
            }
            _predictedHits.RemoveRange(kept, _predictedHits.Count - kept);
            return any;
        }

        private bool AddReplayDamage(in ResolvedHit hit, double amount)
        {
            if (!(amount > 0.0)) return false;
            switch (hit.Effect)
            {
                case HitEffect.DamageIgnoringShield:
                case HitEffect.ProgressiveDamageIgnoringShield:
                    _replayDamageIgnoringShield[hit.DamageType] = (float)Math.Min(float.MaxValue,
                        _replayDamageIgnoringShield[hit.DamageType] + amount);
                    break;
                case HitEffect.Repair:
                    _replayEffects.Repair = (float)Math.Min(float.MaxValue, _replayEffects.Repair + amount);
                    break;
                case HitEffect.EnergyRecharge:
                    _replayEffects.EnergyRecharge = (float)Math.Min(float.MaxValue, _replayEffects.EnergyRecharge + amount);
                    break;
                case HitEffect.ShieldRecharge:
                    _replayEffects.ShieldRecharge = (float)Math.Min(float.MaxValue, _replayEffects.ShieldRecharge + amount);
                    break;
                case HitEffect.SlowDown:
                case HitEffect.Roll:
                case HitEffect.Teleport:
                case HitEffect.Devour:
                case HitEffect.Push:
                case HitEffect.RadialPush:
                    return false;
                case HitEffect.EnergyDrain:
                    _replayEffects.EnergyDrain = (float)Math.Min(float.MaxValue, _replayEffects.EnergyDrain + amount);
                    break;
                case HitEffect.ShieldDrain:
                    _replayEffects.ShieldDrain = (float)Math.Min(float.MaxValue, _replayEffects.ShieldDrain + amount);
                    break;
                default:
                    _replayDamage[hit.DamageType] = (float)Math.Min(float.MaxValue, _replayDamage[hit.DamageType] + amount);
                    break;
            }
            return true;
        }

        // A removed target needs no replay.
        internal void ForgetPredictedHits(EntityId target)
        {
            var kept = 0;
            for (var i = 0; i < _predictedHits.Count; ++i)
                if (_predictedHits[i].Hit.TargetId != target) _predictedHits[kept++] = _predictedHits[i];
            _predictedHits.RemoveRange(kept, _predictedHits.Count - kept);
        }

        internal int PredictedHitCount => _predictedHits.Count;

        private struct PredictedHit
        {
            public readonly ResolvedHit Hit;
            // Beams only: the exclusive end tick and its record sequence, unknown until the end record.
            public long EndTick;
            public ulong EndSequence;

            public PredictedHit(ResolvedHit hit)
            {
                Hit = hit;
                EndTick = long.MaxValue;
                EndSequence = ulong.MaxValue;
            }
        }

        private readonly List<PredictedHit> _predictedHits = new List<PredictedHit>();
        private readonly float[] _replayDamage;
        private readonly float[] _replayDamageIgnoringShield;
        private PendingEffects _replayEffects;
    }
}
