using UnitsNet;

namespace EpsilonCore.Actuator;

public record StepperMotor : IActuatorRotational, IStepper
{
    public StepperMotor(
        string name,
        int boardId,
        int fullStepsPerRotation,
        int microstepsPerFullStep,
        RotationalSpeed maxSpeed,
        RotationalSpeed maxSquareCornerSpeed,
        RotationalSpeed homingSpeed,
        RotationalAcceleration maxAcceleration,
        StepperDriver? driver = null,
        double fitTolerance = DEFAULT_FIT_TOLERANCE,
        RotationalSpeed? instantStopSpeed = null,
        RotationalAcceleration? stopTailDeceleration = null,
        RotationalAcceleration? babystepAcceleration = null,
        RotationalSpeed? babystepSpeed = null,
        RotationalSpeed? qualitySpeed = null,
        RotationalSpeed? qualitySquareCornerSpeed = null,
        RotationalAcceleration? qualityAcceleration = null)
    {
        BabystepSpeed = babystepSpeed ?? maxSquareCornerSpeed;
        QualitySpeed = qualitySpeed ?? maxSpeed;
        QualitySquareCornerSpeed = qualitySquareCornerSpeed ?? maxSquareCornerSpeed;
        QualityAcceleration = qualityAcceleration ?? maxAcceleration;
        InstantStopSpeed = instantStopSpeed ?? maxSquareCornerSpeed;
        StopTailDeceleration = stopTailDeceleration ?? maxAcceleration;
        BabystepAcceleration = babystepAcceleration ?? maxAcceleration;
        Driver = driver;
        FitTolerance = fitTolerance;
        BoardId = boardId;
        Name = name;
        FullStepsPerRotation = fullStepsPerRotation;
        MicrostepsPerFullStep = microstepsPerFullStep;
        MaxSpeed = maxSpeed;
        MaxSquareCornerSpeed = maxSquareCornerSpeed;
        HomingSpeed = homingSpeed;
        MaxAcceleration = maxAcceleration;
    }

    /// <summary>
    /// The default <see cref="FitTolerance"/>: a quarter of a microstep.
    /// </summary>
    public const double DEFAULT_FIT_TOLERANCE = 0.25;

    public uint Id { get; init; } = 0;
    public string Name { get; init; }
    public int BoardId { get; init; }
    public int FullStepsPerRotation { get; init; }
    public int MicrostepsPerFullStep { get; init; }
    public RotationalSpeed MaxSpeed { get; init; }
    public RotationalSpeed MaxSquareCornerSpeed { get; init; }
    public RotationalSpeed HomingSpeed { get; init; }
    public RotationalAcceleration MaxAcceleration { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxSpeed"/>.</remarks>
    public RotationalSpeed QualitySpeed { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxSquareCornerSpeed"/>.</remarks>
    public RotationalSpeed QualitySquareCornerSpeed { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxAcceleration"/>.</remarks>
    public RotationalAcceleration QualityAcceleration { get; init; }

    /// <inheritdoc />
    public StepperDriver? Driver { get; init; }

    /// <inheritdoc />
    public byte? BoardStepper { get; init; }

    /// <inheritdoc />
    public double FitTolerance { get; init; }

    /// <summary>
    /// The fastest it can stop at once without losing steps (at least <see cref="MaxSquareCornerSpeed"/>, checked when it
    /// is added). Defaults to <see cref="MaxSquareCornerSpeed"/>.
    /// </summary>
    public RotationalSpeed InstantStopSpeed { get; init; }

    /// <summary>
    /// How hard it may slow down in a stop tail, when its board stops mid-move. Defaults to
    /// <see cref="MaxAcceleration"/>.
    /// </summary>
    public RotationalAcceleration StopTailDeceleration { get; init; }

    /// <summary>
    /// How hard babysteps speed it up and slow it down. Defaults to <see cref="MaxAcceleration"/>.
    /// </summary>
    public RotationalAcceleration BabystepAcceleration { get; init; }

    /// <summary>
    /// The fastest babysteps go (at most <see cref="InstantStopSpeed"/>, checked when it is added, because a board that
    /// stops drops the babysteps it hasn't made yet at once). Defaults to <see cref="MaxSquareCornerSpeed"/>.
    /// </summary>
    public RotationalSpeed BabystepSpeed { get; init; }

    /// <inheritdoc />
    public StepperLimits Limits => new(
        MaxSpeed.RadiansPerSecond * MicrostepsPerUnit,
        MaxSquareCornerSpeed.RadiansPerSecond * MicrostepsPerUnit,
        InstantStopSpeed.RadiansPerSecond * MicrostepsPerUnit,
        StopTailDeceleration.RadiansPerSecondSquared * MicrostepsPerUnit,
        BabystepAcceleration.RadiansPerSecondSquared * MicrostepsPerUnit,
        BabystepSpeed.RadiansPerSecond * MicrostepsPerUnit);

    /// <inheritdoc />
    /// <remarks>Microsteps per radian.</remarks>
    public double MicrostepsPerUnit => FullStepsPerRotation * MicrostepsPerFullStep / (2 * Math.PI);

    /// <inheritdoc cref="IActuatorRotational.With(uint?, string?, int?, RotationalSpeed?, RotationalSpeed?, RotationalAcceleration?)"/>
    /// <param name="id"></param>
    /// <param name="name"></param>
    /// <param name="boardId"></param>
    /// <param name="maxSpeed"></param>
    /// <param name="homingSpeed"></param>
    /// <param name="maxAcceleration"></param>
    /// <returns></returns>
    public IActuatorRotational With(
        uint? id = null,
        string? name = null,
        int? boardId = null,
        RotationalSpeed? maxSpeed = null,
        RotationalSpeed? homingSpeed = null,
        RotationalAcceleration? maxAcceleration = null)
    {
        return this with
        {
            Id = id is null ? Id : id.Value,
            Name = name is null ? Name : name,
            BoardId = boardId is null ? BoardId : boardId.Value,
            MaxSpeed = maxSpeed is null ? MaxSpeed : maxSpeed.Value,
            HomingSpeed = homingSpeed is null ? HomingSpeed : homingSpeed.Value,
            MaxAcceleration = maxAcceleration is null ? MaxAcceleration : maxAcceleration.Value,
        };
    }

    /// <inheritdoc />
    public IStepper WithDriver(StepperDriver? driver, byte? boardStepper) =>
        this with { Driver = driver, BoardStepper = boardStepper };
}
