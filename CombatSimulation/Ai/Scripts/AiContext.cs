using System;
using System.Collections.Generic;
using CombatSimulation.Core;
using CombatSimulation.Physics;
using CombatSimulation.Runtime;
using GameDatabase.Model;
using Utilites;

namespace CombatSimulation.Ai
{
    // The state one tree reads and writes while it thinks (legacy Combat.Ai.BehaviorTree.Context). Ships are entity IDs;
    // a ship counts while it is in the snapshot.
    public sealed class AiContext
    {
        // Legacy Context._initialTime: list updates are due at the first think.
        public const float InitialTime = -60f;

        internal AiContext(AiShipProfile profile, AiSettings settings, float deltaTime, RandomState random, AiBattle battle)
        {
            Profile = profile;
            _battle = battle;
            Settings = settings;
            DeltaTime = deltaTime;
            _random = random;
            _allWeapons = new AiWeaponList(profile.Weapons);
        }

        public BattleSnapshot Snapshot { get; private set; }
        public ShipState Ship => _ship;
        public AiShipProfile Profile { get; }
        public AiSettings Settings { get; }
        public AiControls Controls { get; } = new AiControls();

        public EntityId TargetShip { get; set; }
        public EntityId LastMessageSender { get; set; }
        public float LastTargetUpdateTime { get; set; } = InitialTime;
        public float LastTextMessageTime { get; set; } = InitialTime;

        // Energy that nodes reserve in this think; every think starts at zero.
        public float LockedEnergy { get; set; }

        // Legacy Context.RestoringEnergy: the RechargeEnergy node waits for the energy to come back.
        public bool RestoringEnergy { get; set; }

        // Legacy Context.SelectedWeapons: the last SelectWeapon choice; null gives every weapon.
        public AiWeaponList SelectedWeapons
        {
            get => _selectedWeapons ?? _allWeapons;
            set => _selectedWeapons = value;
        }

        // Legacy Context.EnergyLevel: the energy that nodes have not reserved in this think.
        public float EnergyLevel => Math.Max(0f, _ship.Energy.Value - LockedEnergy);

        // Legacy Mathf.Clamp01 keeps NaN, so a ship without energy reads NaN and passes every "less than" check.
        public float EnergyLevelPercentage
        {
            get
            {
                var value = (_ship.Energy.Value - LockedEnergy) / _ship.Energy.Max;
                if (value < 0f) return 0f;
                if (value > 1f) return 1f;
                return value;
            }
        }

        // Keep the original deployment until capture explicitly replaces it. The old bay still owns the inventory.
        // A cleared override removes the mothership; a later capture can give the drone another one. A ship has one only
        // after SetMothership.
        public EntityId Mothership => _mothership;

        // Legacy UnitState.Destroyed of the mothership: its slot was destroyed in the deployment that launched the drone
        // (or in the deployment SetMothership saw). A mothership without a slot (a drone or a decoy) is destroyed when it
        // leaves: drones and decoys have no retreat of their own.
        public bool IsMothershipDestroyed => HasMothershipRecord && !IsActive(_mothership) && (!_mothershipHasSlot ||
            TryGetMothershipSlot(out var slot) && slot.Status == UnitStatus.Destroyed && slot.DeploymentCount == _mothershipDeployment);

        // Legacy UnitState.Inactive of the mothership: it left the battle without being destroyed (retreat or vanish).
        public bool IsMothershipRetreated => HasMothershipRecord && !IsActive(_mothership) && !IsMothershipDestroyed;

        // Legacy SetMothershipNode: Context.Mothership of a ship, Type.Owner of a drone. A drone keeps it in its AI
        // only; its world owner and allegiance stay, and a later capture or berserk replaces it.
        public void SetMothership(EntityId id)
        {
            _mothership = id;
            _ownerRemoved = false;
            _aiMothership = true;
            _overrideAtSet = _ship.MothershipOverride;
            _mothershipHasSlot = TryGetShip(id, out var mother) && !mother.IsDrone && !mother.IsDecoy;
            _mothershipUnitId = _mothershipHasSlot ? mother.UnitId : default;
            _mothershipDeployment = TryGetMothershipSlot(out var slot) ? slot.DeploymentCount : 0;
        }

        // A drone's mothership from its bay or the world override, or one SetMothership gave.
        private bool HasMothershipRecord => !_ownerRemoved && (_aiMothership ? !_mothership.IsNull : _ship.IsDrone);

        // Legacy GoBerserkNode sets Type.Owner to null: the drone has no mothership and takes the Undefined side, so it
        // attacks everybody. The allegiance changes when the core applies the command; the mothership is gone now.
        public bool HasOwner => _ship.IsDrone && !_ownerRemoved;

        public void RemoveOwner()
        {
            _ownerRemoved = true;
            _mothership = default;
            Controls.ChangeAllegiance(Allegiance.Undefined);
        }

        // Legacy UnitSideExtensions.IsEnemy on the current allegiances.
        public bool IsEnemy(in ShipState ship) => Allegiances.IsHostile(ship.Allegiance, _ship.Allegiance);
        public bool IsEnemy(in BulletState bullet) => Allegiances.IsHostile(bullet.Allegiance, _ship.Allegiance);
        public bool IsEnemy(in TailSegmentState segment) => Allegiances.IsHostile(segment.Allegiance, _ship.Allegiance);

        // Legacy AiManager.TimeSinceLastPlayerInput: one clock for the battle, from its start or the last player input.
        public float TimeSinceLastPlayerInput => _battle.TimeSinceLastPlayerInput(Snapshot.Tick);

        // Legacy Ship.Broadcast (ShowMessage): a text above the ship. Local only: a duel peer does not see it.
        public void Broadcast(string text, ColorData color) => _battle.Broadcast?.Invoke(_ship.Id, text, color);

        // Legacy EnemyList: up to five enemies other than the main target. The list keeps ships that left the battle
        // until the next update, as legacy does.
        public IReadOnlyList<EntityId> SecondaryTargets => (IReadOnlyList<EntityId>)_targetList ?? Array.Empty<EntityId>();

        // Legacy ThreatList: enemy bullets and asteroids on a collision course. Legacy AiManager reads no threats while more than 30
        // pilots run.
        public IReadOnlyList<EntityId> Threats =>
            _threatsDisabled || _threatList == null ? (IReadOnlyList<EntityId>)Array.Empty<EntityId>() : _threatList;

        public float TimeToCollision => _threatsDisabled || _threatList == null ? float.MaxValue : _timeToHit;

        // Thinks so far; the first think is 1.
        public int FrameId { get; private set; }

        // Seconds between thinks: schedule period × tick length.
        public float DeltaTime { get; }

        // Seconds since the first think, plus one delta: legacy adds the delta before it evaluates.
        public float Time { get; private set; }

        public bool IsActive(EntityId id) => !id.IsNull && Snapshot.TryGetShip(id, out _);

        public bool TryGetShip(EntityId id, out ShipState ship)
        {
            if (!id.IsNull) return Snapshot.TryGetShip(id, out ship);
            ship = default;
            return false;
        }

        public bool TryGetBullet(EntityId id, out BulletState bullet)
        {
            if (!id.IsNull)
            {
                foreach (var item in Snapshot.Bullets)
                {
                    if (item.Id != id) continue;
                    bullet = item;
                    return true;
                }
            }

            bullet = default;
            return false;
        }

        // A bullet or an asteroid of the threat list: its position and velocity.
        public bool TryGetThreat(EntityId id, out Vec2 position, out Vec2 velocity)
        {
            if (TryGetBullet(id, out var bullet))
            {
                position = bullet.Position;
                velocity = bullet.LinearVelocity;
                return true;
            }

            if (TryGetAsteroid(id, out var asteroid))
            {
                position = asteroid.Position;
                velocity = asteroid.LinearVelocity;
                return true;
            }

            position = default;
            velocity = default;
            return false;
        }

        public bool TryGetAsteroid(EntityId id, out AsteroidState asteroid)
        {
            if (!id.IsNull)
            {
                foreach (var item in Snapshot.Asteroids)
                {
                    if (item.Id != id) continue;
                    asteroid = item;
                    return true;
                }
            }

            asteroid = default;
            return false;
        }

        public bool TryGetSegment(EntityId id, out TailSegmentState segment)
        {
            if (!id.IsNull)
            {
                foreach (var item in Snapshot.Segments)
                {
                    if (item.Id != id) continue;
                    segment = item;
                    return true;
                }
            }

            segment = default;
            return false;
        }

        // The position of a ship, an asteroid or a tail segment in the snapshot.
        public bool TryGetBodyPosition(EntityId id, out Vec2 position)
        {
            if (TryGetShip(id, out var ship)) position = ship.Position;
            else if (TryGetAsteroid(id, out var asteroid)) position = asteroid.Position;
            else if (TryGetSegment(id, out var segment)) position = segment.Position;
            else
            {
                position = default;
                return false;
            }

            return true;
        }

        // The state of one of the own ship's devices at the end of the last tick.
        public DeviceState DeviceOf(int deviceIndex) => Snapshot.GetDevices(_ship)[deviceIndex];

        // The side table of any ship in the snapshot, by its definition (AI data, gap 3): target facts such as
        // TargetPriority belong to the other ship. The own ship reads its own profile.
        public AiShipProfile ProfileOf(in ShipState ship)
        {
            if (ship.Id == _ship.Id) return Profile;
            if (ship.IsDecoy) return AiShipProfile.Decoy;
            return _battle.ProfileOf(ship.Definition) ?? throw new InvalidOperationException($"No AI profile for ship {ship.Id}");
        }

        // Legacy Body.Scale of a bullet.
        public float ScaleOf(in BulletState bullet) => _battle.ScaleOf(bullet.Definition) ??
            throw new InvalidOperationException($"No AI scale for bullet {bullet.Id}");

        // Shortest offset across the torus. Legacy subtracts positions; on the torus the nearest image counts.
        public Vec2 Delta(Vec2 from, Vec2 to) => _battle.Arena.Delta(from, to);

        // Legacy Scene.Settings.AreaWidth.
        public float AreaWidth => _battle.Arena.Width;

        // Legacy Helpers.Distance: the gap between the model circles (Body.Scale), at least 0.001.
        public float Distance(in ShipState first, in ShipState second) => Math.Max(0.001f,
            Delta(first.Position, second.Position).Length - 0.5f * ProfileOf(first).ModelScale - 0.5f * ProfileOf(second).ModelScale);

        // Legacy Context.UpdateTargetList.
        public void UpdateTargetList(float cooldown)
        {
            if (_targetList == null)
                _targetList = new List<EntityId>();

            if (Time - _targetListUpdateTime < cooldown) return;
            _targetListUpdateTime = Time;
            TargetLists.UpdateEnemies(this, _targetList, _targetDistances);
        }

        // Legacy Context.UpdateThreatList.
        public void UpdateThreatList(float cooldown)
        {
            if (_threatsDisabled) return;

            if (_threatList == null)
                _threatList = new List<EntityId>();

            if (Time - _threatListUpdateTime < cooldown) return;
            _threatListUpdateTime = Time;
            _timeToHit = TargetLists.UpdateThreats(this, _threatList);
        }

        public bool TrySetValue(int id, bool value)
        {
            if (_flags[id] == value)
                return false;

            _flags[id] = value;
            return true;
        }

        public bool GetValue(int id) => _flags[id];

        // Negative IDs are ignored, as in legacy AutoExpandingList.
        public bool TrySaveTarget(int id, EntityId target)
        {
            if (id < 0) return false;
            while (_savedTargets.Count <= id) _savedTargets.Add(default);
            if (_savedTargets[id] == target)
                return false;

            _savedTargets[id] = target;
            return true;
        }

        public EntityId LoadTarget(int id)
        {
            if (id < 0 || id >= _savedTargets.Count) return default;
            var target = _savedTargets[id];
            return IsActive(target) ? target : default;
        }

        // Uniform integer in [0, count).
        public int NextInt(int count) => count > 0 ? (int)(_random.NextUint() % (uint)count) : 0;

        // Uniform float in [min, max].
        public float NextRange(float min, float max) => min + (max - min) * _random.NextFloat();

        // Legacy RandomExtensions.Percentage(int): a draw only for a value in [0, 100].
        public bool Percentage(int value)
        {
            if (value < 0) return false;
            if (value > 100) return true;
            return NextInt(100) < value;
        }

        // Legacy RandomExtensions.Percentage(float), value a fraction: a draw only for a value in [0, 1).
        public bool Percentage(float value)
        {
            if (value < 0f) return false;
            if (value >= 1f) return true;
            return NextInt(10000) < 10000f * value;
        }

        internal void Update(BattleSnapshot snapshot, in ShipState ship)
        {
            Snapshot = snapshot;
            _ship = ship;
            if (FrameId == 0) Start(snapshot.Tick);
            // An AI-set mothership gives way only when the world override changes after it.
            if (_ship.IsDrone && _ship.MothershipOverride.HasValue && (_aiMothership
                    ? !Nullable.Equals(_ship.MothershipOverride, _overrideAtSet)
                    : FrameId == 0 || _mothership != _ship.MothershipId || _ownerRemoved != _ship.MothershipId.IsNull))
            {
                _mothership = _ship.MothershipId;
                _ownerRemoved = _mothership.IsNull;
                _aiMothership = false;
                _mothershipHasSlot = true;
                _mothershipUnitId = TryGetShip(_mothership, out var mother) ? mother.UnitId : default;
                _mothershipDeployment = TryGetMothershipSlot(out var slot) ? slot.DeploymentCount : 0;
            }
            FrameId++;
            Time = (snapshot.Tick - _firstTick) * Battle.TickDuration + DeltaTime;
            LockedEnergy = 0f;
            _threatsDisabled = _battle.AreThreatsDisabled(snapshot);
        }

        private void Start(long tick)
        {
            _firstTick = tick;
            if (!_ship.IsDrone) return;

            _mothership = _ship.MothershipId;
            _mothershipHasSlot = true;
            _mothershipUnitId = _ship.BayKey.Value.UnitId;
            if (TryGetMothershipSlot(out var slot))
                _mothershipDeployment = slot.DeploymentCount;
        }

        private bool TryGetMothershipSlot(out UnitState slot)
        {
            if (_mothershipHasSlot)
            {
                foreach (var item in Snapshot.Units)
                {
                    if (item.UnitId != _mothershipUnitId) continue;
                    slot = item;
                    return true;
                }
            }

            slot = default;
            return false;
        }

        private readonly AiBattle _battle;
        private readonly AiWeaponList _allWeapons;
        private AiWeaponList _selectedWeapons;
        private readonly List<EntityId> _savedTargets = new List<EntityId>();
        private readonly List<float> _targetDistances = new List<float>();
        private List<EntityId> _targetList;
        private List<EntityId> _threatList;
        private float _targetListUpdateTime = InitialTime;
        private float _threatListUpdateTime = InitialTime;
        private float _timeToHit;
        private bool _threatsDisabled;
        private EntityId _mothership;
        private UnitId _mothershipUnitId;
        private uint _mothershipDeployment;
        private bool _mothershipHasSlot;
        private bool _aiMothership;
        private EntityId? _overrideAtSet;
        private bool _ownerRemoved;
        private BitArray64 _flags;
        private RandomState _random;
        private ShipState _ship;
        private long _firstTick;
    }

    // What the tree pilots of one battle share: the arena, the side tables of ships and bullets, and the pilot count
    // for the legacy threat cut-off. The pilots keep the side tables they read: the lookups may read tables that the
    // main thread changes, so a pilot thread must find every value here (Resolve).
    internal sealed class AiBattle
    {
        // Legacy AiManager._maxControllersBeforeOptimization.
        public const int MaxPilotsWithThreats = 30;

        public AiBattle(Torus arena, Func<ShipDefinition, AiShipProfile> profiles, Func<BulletDefinition, float> bulletScales,
            Action<EntityId, string, ColorData> broadcast = null)
        {
            Arena = arena;
            _profileSource = profiles;
            _scaleSource = bulletScales;
            Broadcast = broadcast;
        }

        public Torus Arena { get; }
        public Action<EntityId, string, ColorData> Broadcast { get; }

        // Null without the lookup or its value.
        public AiShipProfile ProfileOf(ShipDefinition definition)
        {
            if (_profileSource == null) return null;
            if (_profiles.TryGetValue(definition, out var profile)) return profile;
            profile = _profileSource(definition);
            _profiles.Add(definition, profile);
            return profile;
        }

        // Null without the lookup.
        public float? ScaleOf(BulletDefinition definition)
        {
            if (_scaleSource == null) return null;
            if (_scales.TryGetValue(definition, out var scale)) return scale;
            scale = _scaleSource(definition);
            _scales.Add(definition, scale);
            return scale;
        }

        // Keeps the side tables of every ship and bullet of the snapshot, on the thread that may call the lookups.
        public void Resolve(BattleSnapshot snapshot)
        {
            ShipDefinition lastShip = null;
            foreach (var ship in snapshot.Ships)
            {
                if (ship.IsDecoy || ship.Definition == lastShip) continue;
                lastShip = ship.Definition;
                ProfileOf(lastShip);
            }

            BulletDefinition lastBullet = null;
            foreach (var bullet in snapshot.Bullets)
            {
                if (bullet.Definition == null || bullet.Definition == lastBullet) continue;
                lastBullet = bullet.Definition;
                ScaleOf(lastBullet);
            }
        }

        // Legacy AiManager starts the clock at zero with the battle; tick 0 stands for the start.
        public void OnPlayerInput(long tick)
        {
            if (tick > _lastPlayerInputTick) _lastPlayerInputTick = tick;
        }

        public float TimeSinceLastPlayerInput(long tick) => (tick - _lastPlayerInputTick) * Battle.TickDuration;

        public void Register(EntityId ship) => _pilots.Add(ship);

        // Legacy AiManager counts its controllers once per frame. Here: the registered pilots whose ship is in the
        // snapshot, once per tick; pilots of ships that left are dropped.
        public bool AreThreatsDisabled(BattleSnapshot snapshot)
        {
            if (snapshot.Tick == _countTick) return _threatsDisabled;

            _countTick = snapshot.Tick;
            // No lambda: a closure over the snapshot would allocate on every call, also when the count is fresh.
            var count = 0;
            for (var i = 0; i < _pilots.Count; ++i)
                if (snapshot.TryGetShip(_pilots[i], out _))
                    _pilots[count++] = _pilots[i];
            _pilots.RemoveRange(count, _pilots.Count - count);
            _threatsDisabled = _pilots.Count > MaxPilotsWithThreats;
            return _threatsDisabled;
        }

        private readonly Func<ShipDefinition, AiShipProfile> _profileSource;
        private readonly Func<BulletDefinition, float> _scaleSource;
        private readonly Dictionary<ShipDefinition, AiShipProfile> _profiles = new Dictionary<ShipDefinition, AiShipProfile>();
        private readonly Dictionary<BulletDefinition, float> _scales = new Dictionary<BulletDefinition, float>();
        private readonly List<EntityId> _pilots = new List<EntityId>();
        private long _lastPlayerInputTick;
        private long _countTick = long.MinValue;
        private bool _threatsDisabled;
    }

    // Legacy Combat.Ai.ShipControls: the first node that sets course or thrust in a think wins; device bits accumulate.
    // The course is an absolute heading in radians.
    public sealed class AiControls
    {
        public bool RotationLocked { get; private set; }
        public bool MovementLocked { get; private set; }

        public float? Course
        {
            get => _course;
            set
            {
                if (RotationLocked) return;
                _course = value;
                RotationLocked = true;
            }
        }

        public float Thrust
        {
            get => _thrust;
            set
            {
                if (MovementLocked) return;
                _thrust = value;
                MovementLocked = true;
            }
        }

        public ulong Systems => _systems;

        public void ActivateSystem(int index, bool active = true)
        {
            if (index < 0 || index > 63) return;
            if (active)
                _systems |= 1UL << index;
            else
                _systems &= ~(1UL << index);
        }

        public bool IsSystemActivated(int index) => index >= 0 && index <= 63 && ((_systems >> index) & 1) == 1;

        public void DisableSystems() => _systems = 0;

        // One-shot ship commands. Legacy acts on the ship at once, whatever the tree result, so a failed think keeps
        // them; the pilot submits them with the frame of this think.
        public bool HasCommands => _vanish || _allegiance.HasValue || _turretTargetSystems != 0 || _searchTurretSystems != 0;
        public void SetTurretTarget(EntityId target, int device) { _turretTarget = target; _turretTargetSystems |= 1UL << device; }
        public void SearchTurret(int device) => _searchTurretSystems |= 1UL << device;

        public void Vanish() => _vanish = true;

        public void ChangeAllegiance(Allegiance allegiance) => _allegiance = allegiance;

        // Legacy CommonControls clamps the throttle to [0, 1]; a NaN throttle gives no thrust there, so it becomes 0.
        internal PilotControls ToPilotControls() =>
            PilotControls.Create(_course, _thrust > 0f ? _thrust < 1f ? _thrust : 1f : 0f, _systems, vanish: _vanish,
                allegiance: _allegiance, turretTarget: _turretTarget, turretTargetSystems: _turretTargetSystems, searchTurretSystems: _searchTurretSystems);

        internal void ClearCommands()
        {
            _vanish = false;
            _allegiance = null;
            _turretTarget = default;
            _turretTargetSystems = _searchTurretSystems = 0;
        }

        // Movement and devices only; commands stay until ClearCommands.
        internal void Reset()
        {
            _course = null;
            _thrust = 0f;
            _systems = 0;
            RotationLocked = false;
            MovementLocked = false;
        }

        private float? _course;
        private float _thrust;
        private ulong _systems;
        private bool _vanish;
        private Allegiance? _allegiance;
        private EntityId _turretTarget;
        private ulong _turretTargetSystems, _searchTurretSystems;
    }
}
