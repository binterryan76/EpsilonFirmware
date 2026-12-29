using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Machines;
using EpsilonProtocol;

namespace EpsilonCore.Planning;

/// <summary>
/// Refuses, when it is planned, a command that uses an inactive entity
/// (<see cref="MachineStatePredicted.InactiveEntities"/>): one that sends to an inactive board, one that names an
/// inactive temperature controller, output, Z probe or endstop, or a move that changes an axis whose kinematics has an
/// inactive actuator. <see cref="SetEntitiesActiveCommand"/> itself is never refused.
/// </summary>
internal static class InactiveEntityCheck
{
    /// <summary>
    /// Says why a planned command can't run because of inactive entities.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="queued">The command as planned, with its messages and resultant machine.</param>
    /// <param name="initialMachine">The machine it was planned on.</param>
    /// <returns>Why it is refused, or null if it isn't.</returns>
    public static string? Refusal(ICommand command, QueuedCommand queued, MachineStatePredicted initialMachine)
    {
        if (initialMachine.InactiveEntities.Count <= 0 || command is SetEntitiesActiveCommand)
            return null;

        System.Collections.Immutable.IImmutableSet<uint> inactiveCommunicators = initialMachine.InactiveCommunicators;
        foreach (BoardMessage message in queued.Messages)
            if (inactiveCommunicators.Contains(message.CommunicatorId))
            {
                Board? board = initialMachine.Entities.Boards.Values.FirstOrDefault(board => board.CommunicatorId == message.CommunicatorId);
                return $"It sends to board '{board?.Name ?? message.CommunicatorId.ToString()}', which is inactive";
            }

        EntityKey? named = command switch
        {
            SetTargetTempCommand set => new TempControllerKey(set.TempControllerIndex),
            WaitForTempCommand wait => new TempControllerKey(wait.TempControllerIndex),
            SetPinOutputQueueableCommand output => output.Output,
            ProbeCommand probe => new ZProbeKey(probe.ProbeId),
            _ => null,
        };
        if (named.HasValue && initialMachine.IsInactive(named.Value))
            return $"{named.Value} is inactive";
        if (command is MoveIntoEndstopsCommand homing)
            foreach (uint endstop in homing.EndstopIdsToHomeTo)
                if (initialMachine.IsInactive(new EndstopKey(endstop)))
                    return $"{new EndstopKey(endstop)} is inactive";

        if (queued.ResultantMachine is MachineStatePredicted after)
            return MovedInactiveAxis(initialMachine, after);
        return null;
    }

    /// <summary>
    /// Finds an axis that a command moves although an actuator of its kinematics is inactive.
    /// </summary>
    /// <param name="before">The machine before the command.</param>
    /// <param name="after">The machine after it.</param>
    /// <returns>Why the command is refused, or null if it moves no such axis.</returns>
    private static string? MovedInactiveAxis(MachineStatePredicted before, MachineStatePredicted after)
    {
        foreach ((uint id, Motion.Axis.AxisLinear axis) in before.Entities.AxesLinear)
            if (after.Entities.AxesLinear.TryGetValue(id, out Motion.Axis.AxisLinear? moved) && moved.Pos is not null &&
                axis.Pos is not null && moved.Pos != axis.Pos && before.InactiveActuatorOfAxis(id, isLinear: true) is IActuator actuator)
                return $"It moves axis '{axis.Name}', but its actuator '{actuator.Name}' is inactive";
        foreach ((uint id, Motion.Axis.AxisRotational axis) in before.Entities.AxesRotational)
            if (after.Entities.AxesRotational.TryGetValue(id, out Motion.Axis.AxisRotational? moved) && moved.Pos is not null &&
                axis.Pos is not null && moved.Pos != axis.Pos && before.InactiveActuatorOfAxis(id, isLinear: false) is IActuator actuator)
                return $"It moves axis '{axis.Name}', but its actuator '{actuator.Name}' is inactive";
        return null;
    }
}
