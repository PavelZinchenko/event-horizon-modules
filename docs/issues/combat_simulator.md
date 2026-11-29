# Combat Simulator Issues

This file records open problems in `Assets/ModulesShared/CombatSimulation/` and `Assets/ModulesShared/CombatView/`. For the design, see [Combat simulator](../combat_simulator/index.md). Approved differences from legacy are not issues; they are in [Behaviour changes](../combat_simulator/behaviour_changes.md).

Each issue has a severity (High, Medium, or Low) and a status:

- **Confirmed** – the code path is certain.
- **Plausible** – the code is wrong, but the failure needs specific conditions.

The modules are in the `ModulesShared` submodule, which Frontier also uses. A fix there changes both games.

## Defects

### CS1. The AI Chase node does not use the accelerator

**Severity:** Medium. **Status:** Confirmed (found by reading the code on 2026-11-29).

**Where.** [ActionNodes.cs:174](../../CombatSimulation/Ai/Scripts/ActionNodes.cs#L174) (`ChaseNode`), [NodeBuilder.cs:288](../../CombatSimulation/Ai/Scripts/NodeBuilder.cs#L288). Legacy: [ChaseNode.cs:39](../../../Modules/BattleSimulator/Scripts/Combat/AI/BehaviorTree/Nodes/ActionNodes/ChaseNode.cs#L39) (`UseAfterburner`).

**Failure.** Legacy `NodeBuilder` always builds `ChaseNode` with `useSystems` true. At full throttle, legacy `ChaseNode` presses the first `AcceleratorDevice` and then the first warp drive. The afterburner rule: the course error is at most 15°, the energy is at least 50% (or the accelerator is already active), and the target is more than 10 units beyond the selected weapons' minimum range. The core `ChaseNode` gets only the warp drive. An AI ship that chases with an accelerator is therefore slower on the core than on legacy. The core `RamNode` already has the accelerator branch.

**Fix.** Give `ChaseNode` the first accelerator, as `RamNode` has it, and port `UseAfterburner` in the legacy order: the accelerator before the warp drive. Add a test beside the Chase tests in `ActionNodeTests`.
