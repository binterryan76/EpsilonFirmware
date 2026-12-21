using EpsilonCore.Machines;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Units;
using System.Collections.Immutable;
using EpsilonMotion;
using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Commands;

/// <summary>
/// Result returned when queueing or sending commands.
/// </summary>
/// <param name="DisplayMessage">Message to indicate why this result occurred.
///     Exclude trailing periods from this string.</param>
/// <param name="ErrorLevel"><inheritdoc cref="Commands.ErrorLevel"/></param>
/// <param name="Command">The command to be enqueued/sent.</param>
/// <param name="InitialMachine">The machine that the command was queued to.
///     This will be null if the command failed to be queued.</param>
/// <param name="ResultantMachine">The machine that would result if the command was run.
///     This will be null if the command failed to be queued.</param>
public record QueuedCommand(
    ErrorLevel ErrorLevel,
    string DisplayMessage,
    ICommand Command,
    MachineStatePredicted? InitialMachine = null,
    MachineStatePredicted? ResultantMachine = null)
{
    /// <summary>
    /// How long the command takes to run on the board once it starts.
    /// Used to schedule the commands after it at exact board clock times.
    /// Zero for commands that finish instantly or whose duration is unknown (<see cref="IConditionalCommand"/>s).
    /// </summary>
    public Duration ExpectedDuration { get; init; } = Duration.Zero;

    /// <summary>
    /// The messages (defined in <c>protocol.def</c>) to send to the boards, in sending order. The engine puts each
    /// queued command's timing in front of its message just before sending it. Empty if the command failed to be
    /// queued or sends nothing.
    /// </summary>
    public IImmutableList<BoardMessage> Messages { get; init; } = ImmutableList<BoardMessage>.Empty;

    /// <summary>
    /// Returns this result with its protocol v2 <see cref="Messages"/> set, or an <see cref="ErrorLevel.Error"/>
    /// result if any of them failed to encode.
    /// </summary>
    /// <param name="messages">The encoded messages, in sending order.</param>
    /// <returns>The result with the messages, or an error result naming the first message that failed to encode or is
    /// too long (<see cref="CommandTiming.MAX_QUEUED_MESSAGE_LENGTH"/> for a queued message, split across frames if
    /// needed, <see cref="Packing.MAX_MESSAGE_LENGTH"/> for an immediate one).</returns>
    public QueuedCommand WithMessages(IEnumerable<GenericHelpers.Result<BoardMessage>> messages)
    {
        List<BoardMessage> encoded = [];
        foreach (GenericHelpers.Result<BoardMessage> message in messages)
        {
            if (message.IsError)
                return Error(Command, $"Couldn't encode the command's message: {message.Exception!.Message}");
            int limit = message.Value!.Definition.Kind == MessageKind.Queued
                ? CommandTiming.MAX_QUEUED_MESSAGE_LENGTH
                : Packing.MAX_MESSAGE_LENGTH;
            if (message.Value.Bytes.Length > limit)
                return Error(Command, $"The command's {message.Value.Definition.Name} message is {message.Value.Bytes.Length} bytes, " +
                    $"more than the {limit} a message of its kind can be");
            encoded.Add(message.Value);
        }

        return this with { Messages = ImmutableList.CreateRange(encoded) };
    }

    /// <summary>
    /// Estimated run time of an <see cref="IConditionalCommand"/>, whose real duration is only known once the board
    /// reports back (see <see cref="IConditionalCommand.EstimateDuration"/>). Null for other commands.
    /// Only used for run-time estimates and planning priorities, never for scheduling.
    /// </summary>
    public Duration? EstimatedDuration { get; init; }

    /// <summary>
    /// The command's run time for estimates: <see cref="EstimatedDuration"/> if set, otherwise <see cref="ExpectedDuration"/>.
    /// </summary>
    public Duration RunTimeEstimate => EstimatedDuration ?? ExpectedDuration;

    /// <summary>
    /// The speed factor (m) a move command was solved at, or null for commands that aren't solved moves.
    /// When the user's speed factor changes, the boards' virtual clock slows frozen moves by the ratio of the two.
    /// </summary>
    public double? PlannedSpeedFactor { get; init; }

    /// <summary>
    /// Where each board stepper of a <see cref="Planning.TrajectorySlice"/> ends, in substeps of the host's frame (its
    /// actuator's position times microsteps per unit times <see cref="EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP"/>),
    /// keyed by communicator id and board stepper. Smoothing makes steppers lag the planned position while they move,
    /// so this isn't the position of <see cref="ResultantMachine"/>; the I/O thread uses it to know where the steppers
    /// are. Null for other commands.
    /// </summary>
    public IImmutableDictionary<(uint CommunicatorId, byte Stepper), long>? StepperSubstepsAtEnd { get; init; }

    /// <summary>
    /// True if the motion can be planned again from right after this command (a speed factor replan keeps every
    /// command up to one): it sits at a cut between two <see cref="Planning.TrajectorySlice"/>s and the planner can
    /// carry the motion on from there. False for slices, and for move commands whose end falls inside a slice. True
    /// for commands that aren't part of a stream of slices.
    /// </summary>
    public bool IsStreamBoundary { get; init; } = true;

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command was successful.
    /// Commands that send data add their messages with <see cref="WithMessages"/>.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="initialMachine"><inheritdoc cref="InitialMachine"/></param>
    /// <param name="resultantMachine"><inheritdoc cref="ResultantMachine"/></param>
    /// <returns></returns>
    public static QueuedCommand Success(
        ICommand command,
        MachineStatePredicted initialMachine,
        MachineStatePredicted resultantMachine) => new(
            ErrorLevel.Success,
            $"Command queued",
            command,
            initialMachine,
            resultantMachine);

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command was successful
    /// but something notable happened that should probably be reported.
    /// Commands that send data add their messages with <see cref="WithMessages"/>.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="message">Warning message.</param>
    /// <param name="initialMachine"><inheritdoc cref="InitialMachine"/></param>
    /// <param name="resultantMachine"><inheritdoc cref="ResultantMachine"/></param>
    /// <returns></returns>
    public static QueuedCommand Warning(
        ICommand command,
        string message,
        MachineStatePredicted initialMachine,
        MachineStatePredicted resultantMachine) => new(
            ErrorLevel.Warning,
            message,
            command,
            initialMachine,
            resultantMachine);

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command was unnecessary.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="displayMessage"><inheritdoc cref="DisplayMessage"/></param>
    /// <returns></returns>
    public static QueuedCommand Unnecessary(ICommand command, string displayMessage) => new(
        ErrorLevel.Unnecessary,
        displayMessage,
        command);

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command was already queued.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <returns></returns>
    public static QueuedCommand AlreadyQueued(ICommand command) => new(
        ErrorLevel.Unnecessary,
        "Command has already been queued",
        command);

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command failed.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="displayMessage"><inheritdoc cref="DisplayMessage"/></param>
    /// <returns></returns>
    public static QueuedCommand Error(ICommand command, string displayMessage) => new(
        ErrorLevel.Error,
        displayMessage,
        command);

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command failed
    /// because <see cref="MachineStatePredicted"/> doesn't contain the given <see cref="IKinematics"/>.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="machine"></param>
    /// <param name="kinematics"></param>
    /// <returns></returns>
    public static QueuedCommand ErrorMissingKinematicSystem(
        ICommand command,
        MachineStatePredicted machine,
        IKinematics kinematics) =>
            Error(command, $"Machine '{machine.Name}' doesn't contain kinematic system '{kinematics.Name}'");

    /// <summary>
    /// Returns a new <see cref="QueuedCommand"/> indicating the command failed
    /// because <see cref="MachineStatePredicted"/> doesn't contain the given <paramref name="kinematicSystemId"/>.
    /// </summary>
    /// <param name="command"><inheritdoc cref="Command"/></param>
    /// <param name="machine"></param>
    /// <param name="kinematicSystemId"></param>
    /// <returns></returns>
    public static QueuedCommand ErrorMissingKinematicSystem(
        ICommand command,
        MachineStatePredicted machine,
        uint kinematicSystemId) =>
            Error(command, $"Machine '{machine.Name}' doesn't contain kinematic system {kinematicSystemId}");

    public static QueuedCommand ErrorMissingEndstop(ICommand command, uint endstopId) =>
        Error(command, $"Endstop {endstopId} not found");

    public static QueuedCommand TargetTempTooHigh(ICommand command, Temperature targetTemp, Temperature maxTargetTemp, DisplayUnits displayUnits)
        => Error(command, $"Requested target temp ({displayUnits!.ToDisplay(targetTemp)}) exceeds temperature controller's max target temp({displayUnits!.ToDisplay(maxTargetTemp)})");

    public static QueuedCommand AlreadyAtTargetTemp(ICommand command, uint tempControllerIndex, Temperature targetTemp, DisplayUnits displayUnits)
        => Unnecessary(command, $"Temperarure conroller {tempControllerIndex} already at requested target temp ({displayUnits!.ToDisplay(targetTemp)})");

    public static QueuedCommand TempControllerNotAssignedToMachine(ICommand command, uint tempControllerIndex, string machineName)
        => Error(command, $"Temperarure conroller {tempControllerIndex} not assigned to machine '{machineName}'");
}
