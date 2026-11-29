# Combat simulator

`Assets/ModulesShared/CombatSimulation/` is the new battle simulator. It will replace `Assets/Modules/BattleSimulator/` ([battle simulator](../../../../docs/battle_simulator.md)). Event Horizon and Frontier share one copy through the `ModulesShared` submodule ([Gui: Shared code constraint](../gui.md#shared-code-constraint)).

## Status

| Game | Status |
| --- | --- |
| Event Horizon | Quick combat, campaign battles and planet exploration run on the core when `CombatSettings.UseNewCombatSimulator` is true. The flag also shows the online duel, which runs only on the core. The legacy `BattleSimulator` stays the default. |
| Frontier | Every battle mode runs on the core when `CombatSettings.UseNewCombatSimulator` is true or the Editor override is on. The built-in data sets the flag to false. The online duel runs only on the core. The legacy `BattleSimulator` stays the default. |

[Unity integration](unity_integration.md) describes Event Horizon's code. Frontier has its own adapters, modes and ship mapper; the views and the game-neutral integration code are shared.

The physics library and the core have known limits: [Physics library](physics.md), [Unity integration](unity_integration.md#known-limits).

## Parts

| Part | Contents |
| --- | --- |
| [Network library](network.md) | Peer and transport contracts, channels, encoding, tick clock. |
| [Runtime network session](runtime_session.md) | Session API, handshake, session thread, duel scene and lobby, controls, wire format. |
| [Core foundation](core.md) | Battle setup, tick stages, identity, roster, engine, contacts, damage, result and timer, allegiance, snapshots, pilots, scripted battle. |
| [Battle modes](battle_modes.md) | Rules and modes, mode actions and commands, pickups, respawn, unit performance, `RosterMode`, world size. |
| [Core network authority](core_network.md) | Authority, outgoing hits, inbound owner records, fire confirmations, corrections, homing missile sync. |
| [Core weapons and bullets](core_weapons.md) | Bullets, missiles, triggers, impacts, damage effects, harpoons, satellites, weapon classes, beams. |
| [Core devices](core_devices.md) | Point defense, drone bays, repair bots, decoys, shields, teleporter, gravity generator, asteroids, device statuses. |
| [Unity integration](unity_integration.md) | Scene selection, adapter, ship and pilot mapping, views, known limits. |
| [Behaviour changes](behaviour_changes.md) | Every approved difference from the legacy simulator, and the proposals kept as legacy. |
| [Known issues](../issues/combat_simulator.md) | Open defects of the simulator and its views. |
| [Physics library](physics.md) | Physics world, contacts, shapes, depenetration, queries, joints. |
| [Gate harness](gate_harness.md) | Physics and network gate harness, relay, gate matrix and results. |

## Assemblies

| Assembly | Folder | References |
| --- | --- | --- |
| `CombatSimulation.Physics` | `Physics/` | `Utilites` |
| `CombatSimulation.Physics.Tests` (Editor) | `Physics/Tests/` | `CombatSimulation.Physics`, `Utilites` |
| `CombatSimulation.Core` | `Core/` | `CombatSimulation.Physics`, `Utilites`, `Diagnostics` |
| `CombatSimulation.Modes` | `Modes/` | `CombatSimulation.Core`, `CombatSimulation.Physics`, `Utilites` |
| `CombatSimulation.Core.Tests` (Editor) | `Core/Tests/` | `CombatSimulation.Core`, `CombatSimulation.Modes`, `CombatSimulation.Physics`, `CombatSimulation.Runtime`, `Utilites` |
| `CombatSimulation.Runtime` | `Runtime/` | `CombatSimulation.Core`, `CombatSimulation.Physics`, `CombatSimulation.Network` |
| `CombatSimulation.Runtime.Tests` (Editor) | `Runtime/Tests/` | `CombatSimulation.Core`, `CombatSimulation.Modes`, `CombatSimulation.Physics`, `CombatSimulation.Network`, `CombatSimulation.Runtime` |
| `CombatSimulation.Network` | `Network/` | `Utilites` |
| `CombatSimulation.Network.Tests` (Editor) | `Network/Tests/` | `CombatSimulation.Network`, `Utilites` |
| `CombatSimulation.Relay` | `Relay/` | `CombatSimulation.Network`, Unity Transport, Collections, Services (Core, Authentication, Multiplayer) |
| `CombatSimulation.Relay.Tests` (Editor) | `Relay/Tests/` | `CombatSimulation.Relay`, `CombatSimulation.Network`, Unity Transport, Collections |

Rules:

1. Physics, Core, Modes, Runtime and Network are engine-free (`noEngineReferences: true`). Follow the [engine-free module rules](../../../../docs/architecture.md#engine-free-modules).
2. The new core and the old `BattleSimulator` do not reference each other, in either direction.
3. The engine-free assemblies do not reference `Database` or `ShipConstructor`. Each game's ship mapper builds the core definitions from its database, with contracts shared with Frontier.
4. Unit tests go into `Physics/Tests/`, `Core/Tests/`, `Network/Tests/` or `Runtime/Tests/` with an Editor-only asmdef. `Tests~/EngineFree.Tests.csproj` compiles all four. `Relay` is not engine-free: its tests run only in the Unity Test Runner. Existing pilot tests remain in `Core/Tests/`.
5. Core grants internal access to Runtime and the Core, Runtime and AI test assemblies. Core does not reference Network or the application.
6. Physics, Core, Modes and Runtime are `autoReferenced`, so the application adapter in Assembly-CSharp can use them. An asmdef cannot reference Assembly-CSharp, where the application contracts live.
