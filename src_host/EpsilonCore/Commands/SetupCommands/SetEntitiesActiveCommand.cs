using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Makes entities inactive or active again (<see cref="MachineStatePredicted.InactiveEntities"/>), as a tool changer's
/// hooks do when a tool's board is unplugged and plugged back in. Needs the machine at rest.
/// <para>Deactivating first turns the entities off on their boards while those are still connected: heaters off (in
/// the predicted state too), outputs to 0 and steppers disabled, which unhomes their kinematics' axes except those
/// that keep their position (<see cref="MachineStatePredicted.WithAxesUnpowered"/>). Once that is done, the engine
/// closes the communicator of each board that became inactive; the board keeps its id, and nothing is sent to it.</para>
/// <para>Reactivating a board reattaches it when the queue gets there: the engine makes its communicator from its
/// <see cref="Communication.CommunicatorDefinition"/> again, retrying until <see cref="ReattachTimeout"/>, identifies
/// it, checks it is the same board (its unique id) and sends its setup again
/// (<see cref="EntitySetup.BoardMessages"/>); the command resolves once that is done. A failure latches
/// <see cref="Machines.Faults.FaultType.ReattachFailed"/>. Commands after it for that board wait for it to be
/// identified and its clock synced, as at startup.</para>
/// </summary>
/// <param name="Keys">The entities; a board's key covers everything on it.</param>
/// <param name="Active">True to make them active, false to make them inactive.</param>
/// <param name="ReattachTimeout">How long reattaching a board may take (USB enumeration is slow), or null for
/// <see cref="DefaultReattachTimeout"/>.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetEntitiesActiveCommand(
    IImmutableSet<EntityKey> Keys,
    bool Active,
    Duration? ReattachTimeout = null,
    CommandSource? Source = null) : ICommand
{
    /// <summary>
    /// How long reattaching a board may take when no <see cref="ReattachTimeout"/> is given.
    /// </summary>
    public static readonly Duration DefaultReattachTimeout = Duration.FromSeconds(5);

    /// <inheritdoc />
    public string Description => $"{(Active ? "Activate" : "Deactivate")} {string.Join(", ", Keys)}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <summary>
    /// <see cref="ReattachTimeout"/>, or <see cref="DefaultReattachTimeout"/> if none was given.
    /// </summary>
    public Duration Timeout => ReattachTimeout ?? DefaultReattachTimeout;

    /// <summary>
    /// The communicators of the boards a planned command reattaches: inactive before it and active after it.
    /// </summary>
    /// <param name="queued">The planned command.</param>
    /// <returns>Their communicator ids; none for a command that reattaches nothing.</returns>
    public static IImmutableSet<uint> ReattachedCommunicators(QueuedCommand queued) =>
        queued is { Command: SetEntitiesActiveCommand { Active: true }, InitialMachine: { } before, ResultantMachine: { } after }
            ? before.InactiveCommunicators.Except(after.InactiveCommunicators)
            : ImmutableHashSet<uint>.Empty;

    /// <summary>
    /// The communicators of the boards a planned command detaches: active before it and inactive after it.
    /// </summary>
    /// <param name="queued">The planned command.</param>
    /// <returns>Their communicator ids; none for a command that detaches nothing.</returns>
    public static IImmutableSet<uint> DetachedCommunicators(QueuedCommand queued) =>
        queued is { Command: SetEntitiesActiveCommand { Active: false }, InitialMachine: { } before, ResultantMachine: { } after }
            ? after.InactiveCommunicators.Except(before.InactiveCommunicators)
            : ImmutableHashSet<uint>.Empty;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Keys.Count <= 0)
            return QueuedCommand.Unnecessary(this, "No entities were given");
        foreach (EntityKey key in Keys)
        {
            Result<object> found = initialMachine.Entities.Find(key);
            if (found.IsError)
                return QueuedCommand.Error(this, $"{key} of machine '{initialMachine.Name}': {found.Exception.Message}");
        }
        if (!(Timeout > Duration.Zero))
            return QueuedCommand.Error(this, $"The reattach timeout must be above 0, not {Timeout}");
        return Active ? Activate(initialMachine) : Deactivate(initialMachine);
    }

    /// <summary>
    /// Plans deactivating the entities: turns them off, then marks them inactive.
    /// </summary>
    /// <param name="initialMachine">The machine before the command.</param>
    /// <returns>The planned command.</returns>
    private QueuedCommand Deactivate(MachineStatePredicted initialMachine)
    {
        IImmutableSet<EntityKey> inactive = initialMachine.InactiveEntities.Union(Keys);
        if (inactive.SetEquals(initialMachine.InactiveEntities))
            return QueuedCommand.Unnecessary(this, $"{string.Join(", ", Keys)} {(Keys.Count == 1 ? "is" : "are")} already inactive");
        MachineStatePredicted marked = initialMachine with { InactiveEntities = inactive };
        List<EntityKey> newlyInactive = [.. initialMachine.Entities.Keys.Where(key => marked.IsInactive(key) && !initialMachine.IsInactive(key))];

        MachineStatePredicted state = initialMachine;
        List<Result<BoardMessage>> messages = [];
        List<string> notes = [];

        // Heaters off, so a hot heater isn't unplugged while it heats.
        foreach (TempController controller in initialMachine.Entities.TempControllers.Values)
        {
            if (!newlyInactive.Contains(new TempControllerKey(controller.Id)) && !newlyInactive.Contains(new HeaterKey(controller.HeaterId)))
                continue;
            if (Apply(new TurnHeaterOffCommand(controller.Id, Source), ref state, messages) is string error)
                return QueuedCommand.Error(this, error);
        }

        // Outputs to 0, but temperature controlled ones, which their board runs until it is unplugged.
        foreach ((IoDeviceKey key, IoDevice device) in initialMachine.Entities.IoDevices)
        {
            if (!device.IsOutput || device.TemperatureControl is not null || !newlyInactive.Contains(key))
                continue;
            if (Apply(new SetPinOutputQueueableCommand(key, 0, Source), ref state, messages) is string error)
                return QueuedCommand.Error(this, error);
        }

        // Steppers disabled: their kinematics' axes lose their positions unless they keep them.
        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        Dictionary<uint, byte> masks = [];
        HashSet<uint> unpoweredLinear = [], unpoweredRotational = [];
        int linearIndex = 0, rotationalIndex = 0, axisLinear = 0, axisRotational = 0;
        foreach (IKinematics kinematics in system.Kinematics)
        {
            IEnumerable<IActuator> actuators = [
                .. system.ActuatorsLinear.Skip(linearIndex).Take((int)kinematics.ActuatorLinearCount),
                .. system.ActuatorsRotational.Skip(rotationalIndex).Take((int)kinematics.ActuatorRotationalCount)];
            bool powerLost = false;
            foreach (IActuator actuator in actuators)
            {
                EntityKey key = actuator is IActuatorLinear ? new ActuatorLinearKey(actuator.Id) : new ActuatorRotationalKey(actuator.Id);
                if (!newlyInactive.Contains(key) || actuator is not IStepper { BoardStepper: byte stepper } ||
                    actuator.BoardId < 0 || !initialMachine.Entities.Boards.TryGetValue((uint)actuator.BoardId, out Board? board))
                    continue;
                masks[board.CommunicatorId] = (byte)(masks.GetValueOrDefault(board.CommunicatorId) | (1 << stepper));
                powerLost = true;
            }
            if (powerLost)
            {
                unpoweredLinear.UnionWith(system.AxisIdsLinear.Skip(axisLinear).Take((int)kinematics.AxisLinearCount));
                unpoweredRotational.UnionWith(system.AxisIdsRotational.Skip(axisRotational).Take((int)kinematics.AxisRotationalCount));
            }
            linearIndex += (int)kinematics.ActuatorLinearCount;
            rotationalIndex += (int)kinematics.ActuatorRotationalCount;
            axisLinear += (int)kinematics.AxisLinearCount;
            axisRotational += (int)kinematics.AxisRotationalCount;
        }
        foreach ((uint communicator, byte mask) in masks)
            messages.Add(BoardMessage.Encode(communicator, nameof(CommandCode.SET_MOTORS_ENABLED), mask, false));
        if (unpoweredLinear.Count > 0 || unpoweredRotational.Count > 0)
            state = state.WithAxesUnpowered(unpoweredLinear, unpoweredRotational);

        MachineStatePredicted resultantMachine = state with { InactiveEntities = inactive };
        return QueuedCommand.Success(this, initialMachine, resultantMachine).WithMessages(messages);
    }

    /// <summary>
    /// Plans one of the commands that turn entities off, for <see cref="Deactivate"/>: its state carries on and its
    /// messages are collected. One that is unnecessary (a heater already off) is left out.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="state">The state so far; advanced past the command.</param>
    /// <param name="messages">The messages so far; its messages are added.</param>
    /// <returns>Why it can't be planned, or null.</returns>
    private static string? Apply(ICommand command, ref MachineStatePredicted state, List<Result<BoardMessage>> messages)
    {
        QueuedCommand queued = command.EnqueueCommandSpecific(state);
        if (queued.ErrorLevel == ErrorLevel.Unnecessary)
            return null;
        if (queued.ErrorLevel == ErrorLevel.Error || queued.ResultantMachine is null)
            return $"{command.Description}: {queued.DisplayMessage}";
        state = queued.ResultantMachine;
        messages.AddRange(queued.Messages.Select(message => (Result<BoardMessage>)message));
        return null;
    }

    /// <summary>
    /// Plans reactivating the entities: marks them active and, for each board that becomes active, sends its setup
    /// again (the engine reattaches it first).
    /// </summary>
    /// <param name="initialMachine">The machine before the command.</param>
    /// <returns>The planned command.</returns>
    private QueuedCommand Activate(MachineStatePredicted initialMachine)
    {
        if (!Keys.Any(initialMachine.InactiveEntities.Contains))
            return QueuedCommand.Unnecessary(this, $"{string.Join(", ", Keys)} {(Keys.Count == 1 ? "isn't" : "aren't")} marked inactive");
        MachineStatePredicted resultantMachine = initialMachine with { InactiveEntities = initialMachine.InactiveEntities.Except(Keys) };

        List<Result<BoardMessage>> messages = [];
        Duration duration = Duration.Zero;
        foreach (uint communicator in initialMachine.InactiveCommunicators.Except(resultantMachine.InactiveCommunicators).Order())
        {
            Board board = initialMachine.Entities.Boards.Values.First(board => board.CommunicatorId == communicator);
            if (!initialMachine.Entities.Communicators.ContainsKey(communicator))
                return QueuedCommand.Error(this, $"Board '{board.Name}' has no communicator definition, so it can't be reattached");
            Result<BoardMessage[]> setup = EntitySetup.BoardMessages(initialMachine.Entities, communicator);
            if (setup.IsError)
                return QueuedCommand.Error(this, $"Board '{board.Name}' can't be set up again: {setup.Exception.Message}");
            messages.AddRange(setup.Value!.Select(message => (Result<BoardMessage>)message));
            foreach (IStepper stepper in StepperSetup.DrivenSteppers(initialMachine.Entities).Where(stepper => stepper.BoardId == board.Id))
                duration += StepperSetup.ExpectedDuration(initialMachine.Entities, stepper);
        }

        List<EntityKey> stillInactive = [.. Keys.Where(resultantMachine.IsInactive)];
        QueuedCommand result = stillInactive.Count > 0
            ? QueuedCommand.Warning(this,
                $"{string.Join(", ", stillInactive)} {(stillInactive.Count == 1 ? "stays" : "stay")} inactive: {(stillInactive.Count == 1 ? "it is" : "they are")} on something that is still inactive",
                initialMachine, resultantMachine)
            : QueuedCommand.Success(this, initialMachine, resultantMachine);
        return (result with { ExpectedDuration = duration }).WithMessages(messages);
    }
}
