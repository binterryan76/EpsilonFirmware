using UnitsNet;

namespace EpsilonCore.Helpers;

public static class Constants
{
    public const string EPSILON_CORE_VERSION = "0.1";

    /// <summary>
    /// Maximum number of bytes that can be stored in the command buffer.
    /// This corresponds to EpsilonFollower Constants.h COMMAND_BUFFER_SIZE.
    /// </summary>
    public const int BOARD_COMMAND_BUFFER_SIZE = 2048;

    /// <summary>
    /// How long the blocking <see cref="Engine.EpsilonEngine.SendImmediate"/> waits for the I/O thread to send an
    /// immediate command before giving up.
    /// </summary>
    public const int SEND_IMMEDIATE_TIMEOUT_MILLISECONDS = 5000;

    /// <summary>
    /// The firmware version (<c>epsilon::FIRMWARE_VERSION</c>) this host speaks to. A board reporting another version
    /// in <c>IDENTIFY_RESPONSE</c> latches <see cref="Machines.Faults.FaultType.ProtocolMismatch"/>. Bump both together
    /// whenever the protocol changes outside <c>protocol.def</c> (framing, link, packing, timing).
    /// </summary>
    public const uint FIRMWARE_VERSION = 11;

    /// <summary>
    /// How long <see cref="Engine.EpsilonEngine.IdentifyBoardAsync"/> waits for a board's identity.
    /// </summary>
    public const int IDENTIFY_TIMEOUT_MILLISECONDS = 5000;

    /// <summary>
    /// How long <see cref="Engine.EpsilonEngine.Dispose()"/> waits for the engine's threads to shut the boards down and stop.
    /// </summary>
    public const int ENGINE_SHUTDOWN_TIMEOUT_MILLISECONDS = 5000;

    /// <summary>
    /// Default number of <see cref="Engine.Planner"/> worker threads: one per logical processor, leaving one for the
    /// I/O thread. Overridden by <see cref="Engine.EngineOptions.PlannerWorkerCount"/>.
    /// </summary>
    public static readonly int DEFAULT_PLANNER_WORKER_COUNT = Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>
    /// How far ahead, in seconds of machine time, each machine's planned commands should reach. Planning a machine
    /// with less than this is urgent; planning beyond it uses spare time. Queued moves are only solved without more
    /// moves behind them (ending at zero velocity) once the machine would otherwise have less than this planned.
    /// </summary>
    public const double PLANNING_HORIZON_SECONDS = 4.0;

    /// <summary>
    /// How many script calls deep a call stack may go (the program at the bottom isn't counted). A script that calls
    /// itself isn't necessarily infinite, since scripts have conditions, so instead of detecting loops a call deeper
    /// than this fails with <see cref="Machines.Faults.FaultType.ScriptFailed"/>.
    /// </summary>
    public const int MAX_SCRIPT_CALL_DEPTH = 16;

    /// <summary>
    /// The longest a <see cref="Engine.Planner"/> worker plans one machine before letting the planner pick the most
    /// urgent machine again.
    /// </summary>
    public const int PLANNING_CHUNK_MILLISECONDS = 10;

    /// <summary>
    /// Estimated time to home one axis, used for run-time estimates of
    /// <see cref="Commands.MotionCommands.MoveIntoEndstopsCommand"/>.
    /// </summary>
    public const double HOMING_ESTIMATE_SECONDS_PER_AXIS = 10.0;

    /// <summary>
    /// Temperature a run-time estimate assumes for a thermometer that hasn't reported one (for example when the machine
    /// isn't connected).
    /// </summary>
    public static readonly Temperature ESTIMATE_START_TEMPERATURE = Temperature.FromDegreesCelsius(25);

    /// <summary>
    /// The most data packet bytes a machine may have planned but not resolved before spare-time planning stops for it.
    /// Beyond it, the rest of the program is only previewed (durations, no step data) and is planned again when the
    /// urgent tier reaches it.
    /// </summary>
    public const long PLAN_MEMORY_BUDGET_BYTES = 256L * 1024 * 1024;

    /// <summary>
    /// Moves that were sent, or that start within this many seconds, are frozen: a speed factor change doesn't replan
    /// them (the boards' virtual clock slows them instead), so the boards' buffers can't run dry while moves are replanned.
    /// </summary>
    public const double FROZEN_WINDOW_SECONDS = 1.0;

    /// <summary>
    /// Slowest rate k the boards' virtual clocks may run at.
    /// </summary>
    public const double MIN_TIME_SCALE = 0.1;

    /// <summary>
    /// How fast the boards ramp k toward a new value, in k per second, so a speed change never needs infinite acceleration.
    /// </summary>
    public const double TIME_SCALE_RAMP_PER_SECOND = 1.0;

    /// <summary>
    /// How far ahead of now the host schedules an immediate change of k, so every board receives it before the shared
    /// tick at which they all switch.
    /// </summary>
    public const double TIME_SCALE_SWITCH_LEAD_SECONDS = 0.05;

    /// <summary>
    /// Smallest speed factor S a user can set.
    /// </summary>
    public const double MIN_SPEED_FACTOR = 0.1;

    /// <summary>
    /// Largest speed factor S a user can set. Moves are still limited by their actuators' maximum speeds.
    /// </summary>
    public const double MAX_SPEED_FACTOR = 10.0;

    /// <summary>
    /// A board that answers clock sync requests is lost if nothing arrives from it for this long. Boards that have never
    /// answered one can only be found lost by a failed send.
    /// </summary>
    public const double BOARD_LOST_AFTER_SECONDS = 5.0;

    /// <summary>
    /// A board is lost after the link resends this many times (each after <see cref="Communication.ICommunicator.ResendTimeout"/>
    /// without an ack) with nothing at all received from it: about a second at the default 50 ms timeout. Long enough to
    /// ride out a burst of noise or a busy USB bus, short enough that a pulled cable stops the machine quickly. Silence
    /// while nothing is outstanding is caught by <see cref="BOARD_LOST_AFTER_SECONDS"/> instead.
    /// </summary>
    public const int LINK_MAX_RESENDS_WITHOUT_REPLY = 20;

    /// <summary>
    /// How long the host's link waits before sending an ack-only frame, in case a frame it is about to send can carry the
    /// ack instead.
    /// </summary>
    public const double LINK_ACK_DELAY_SECONDS = 0.001;

    /// <summary>
    /// A queued command must be on every one of its boards this long before it is due to start. If a board hasn't
    /// acknowledged it by then, the command and everything after it are cancelled on every board
    /// (<see cref="Commands.CommandCode.CANCEL_FROM"/>), so all boards stop after the same command. A board that comes
    /// back before then loses nothing.
    /// </summary>
    public const double RECOVERY_DEADLINE_SECONDS = 0.05;

    /// <summary>
    /// How often the host tries to reach a lost board.
    /// </summary>
    public const double LOST_BOARD_POLL_SECONDS = 1.0;

    /// <summary>
    /// How long a machine's healthy boards keep their heaters and motor positions while another board is lost. After
    /// it, the host turns them off (emergency stop) and the machine is rebuilt when the lost board returns. Boards apply
    /// the same hold when they lose the host. Clock sync requests are the heartbeat, so their interval must stay well
    /// below it.
    /// </summary>
    public const double COMMUNICATION_HOLD_SECONDS = 300.0;

    public static readonly double ROOT_2_MINUS_1 = Math.Sqrt(2.0) - 1.0;
    public const double VERY_SMALL_NUMBER = 1e-9;
    public static readonly Length VERY_SMALL_LENGTH = Length.FromMillimeters(VERY_SMALL_NUMBER);
    public static readonly Angle VERY_SMALL_ANGLE = Angle.FromRadians(VERY_SMALL_NUMBER);
    public static readonly Speed VERY_SMALL_SPEED = Speed.FromMillimetersPerSecond(VERY_SMALL_NUMBER);
    public static readonly RotationalSpeed VERY_SMALL_ROTATIONAL_SPEED = RotationalSpeed.FromRadiansPerSecond(VERY_SMALL_NUMBER);
    public static readonly Acceleration VERY_SMALL_ACCELERATION = Acceleration.FromMillimetersPerSecondSquared(VERY_SMALL_NUMBER);
    public static readonly RotationalAcceleration VERY_SMALL_ROTATIONAL_ACCELERATION = RotationalAcceleration.FromRadiansPerSecondSquared(VERY_SMALL_NUMBER);
    public static readonly Duration VERY_SMALL_DURATION = Duration.FromSeconds(VERY_SMALL_NUMBER);
    public static readonly Frequency VERY_SMALL_FREQUENCY = Frequency.FromHertz(VERY_SMALL_NUMBER);

    public static readonly Length LARGEST_LENGTH = Length.FromMillimeters(double.MaxValue);
    public static readonly Angle LARGEST_ANGLE = Angle.FromRadians(double.MaxValue);
    public static readonly Speed LARGEST_SPEED = Speed.FromMillimetersPerSecond(double.MaxValue);
    public static readonly RotationalSpeed LARGEST_ROTATIONAL_SPEED = RotationalSpeed.FromRadiansPerSecond(double.MaxValue);
    public static readonly Acceleration LARGEST_ACCELERATION = Acceleration.FromMillimetersPerSecondSquared(double.MaxValue);
    public static readonly RotationalAcceleration LARGEST_ROTATIONAL_ACCELERATION = RotationalAcceleration.FromRadiansPerSecondSquared(double.MaxValue);
    public static readonly Duration LARGEST_DURATION = Duration.FromSeconds(double.MaxValue);
    public static readonly Frequency LARGEST_FREQUENCY = Frequency.FromHertz(double.MaxValue);
}
