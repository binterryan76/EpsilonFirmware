namespace EpsilonCore.Machines.Faults;

/// <summary>
/// The kinds of fault that stop a <see cref="Machine"/>. A detected fault is latched in <see cref="Machine.Faults"/>
/// until it is cleared with a <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/>.
/// Whether a fault type may be cleared automatically (for example by a trigger) is set by the machine's
/// <see cref="FaultPolicy"/>.
/// </summary>
public enum FaultType
{
    /// <summary>
    /// An emergency stop was sent or a board reported one, for example from a hardware stop button.
    /// </summary>
    EmergencyStop,

    /// <summary>
    /// A board reported that a sent command failed, or a conditional command couldn't be resolved,
    /// for example an endstop that was never reached.
    /// </summary>
    CommandFailed,

    /// <summary>
    /// A command was rejected by the host before it was sent, for example because it failed validation
    /// or its data packets couldn't be built.
    /// </summary>
    CommandInvalid,

    /// <summary>
    /// A data packet couldn't be sent to a board.
    /// </summary>
    CommunicationFailed,

    /// <summary>
    /// A board didn't respond in time: a command took much longer than expected or a pause wasn't confirmed.
    /// </summary>
    WatchdogTimeout,

    /// <summary>
    /// Axis positions can't be worked out from where the boards say their steppers are (the kinematics failed), so
    /// every axis must be homed again.
    /// </summary>
    PositionLost,

    /// <summary>
    /// A board reported a fault without saying which kind. Used until the communication protocol can report
    /// fault types.
    /// </summary>
    BoardFault,

    /// <summary>
    /// A heater's temperature rose or fell unexpectedly while it was being controlled (thermal runaway).
    /// </summary>
    HeaterRunaway,

    /// <summary>
    /// A heater couldn't reach its target temperature in time.
    /// </summary>
    HeaterUnreachable,

    /// <summary>
    /// A thermometer reads as disconnected or shorted.
    /// </summary>
    ThermistorOpen,

    /// <summary>
    /// A motor driver reported too much current.
    /// </summary>
    MotorOvercurrent,

    /// <summary>
    /// A stepper driver didn't answer over its UART, so a setting couldn't be written to it (a TMC2209 doesn't answer
    /// without motor power). Its motor may run on the wrong microstepping or current.
    /// </summary>
    DriverUnreachable,

    /// <summary>
    /// The host hit an unexpected error (an exception) while planning or talking to the machine's boards.
    /// Only this machine stops; the engine keeps serving the others.
    /// </summary>
    InternalError,

    /// <summary>
    /// The machine's initialization routine failed while the machine was being rebuilt after a communication fault.
    /// It isn't retried automatically; call <see cref="Engine.EpsilonEngine.ReinitializeAsync"/> once the cause is fixed.
    /// </summary>
    InitializationFailed,

    /// <summary>
    /// A board's firmware doesn't speak this host's protocol (a different <c>protocol.def</c> or firmware version, see
    /// <see cref="Boards.BoardIdentity.CheckCompatible"/>). The board stays connected, so it can still be queried and
    /// reflashed, but every queued command for it is refused.
    /// </summary>
    ProtocolMismatch,

    /// <summary>
    /// A board that was lost ran part of a command spanning several boards on its own, so the boards finished
    /// different amounts of it. Positions are still known, but the path between them wasn't followed: check the
    /// machine (and the work) before clearing.
    /// </summary>
    PathInterrupted,

    /// <summary>
    /// A script called with <see cref="Commands.ScriptCommands.RunScriptCommand"/> failed: it threw, returned an error,
    /// didn't compile, isn't registered or was called deeper than <see cref="Helpers.Constants.MAX_SCRIPT_CALL_DEPTH"/>.
    /// The commands it enqueued before failing still run, but nothing after them is planned.
    /// </summary>
    ScriptFailed,

    /// <summary>
    /// A board being reactivated (<see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>) couldn't be reattached:
    /// it wasn't found, it didn't answer within the command's timeout, or a different board answered (a tool changer
    /// that picked up the wrong tool). The message says which. The board stays inactive.
    /// </summary>
    ReattachFailed,
}
