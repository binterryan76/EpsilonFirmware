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
