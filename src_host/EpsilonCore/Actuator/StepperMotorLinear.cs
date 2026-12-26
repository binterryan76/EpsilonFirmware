using UnitsNet;

namespace EpsilonCore.Actuator;

public record StepperMotorLinear : IActuatorLinear, IStepper
{
    public StepperMotorLinear(
        uint id,
        string name,
        int boardID,
        int fullStepsPerRotation,
        int microstepsPerFullStep,
        Speed maxSpeed,
        Speed maxSquareCornerSpeed,
        Speed homingSpeed,
        Acceleration maxAcceleration,
        Length rotationDistance,
        StepperDriver? driver = null,
        double fitTolerance = DEFAULT_FIT_TOLERANCE,
        Speed? instantStopSpeed = null,
        Acceleration? stopTailDeceleration = null,
        Acceleration? babystepAcceleration = null,
        Speed? babystepSpeed = null,
        Speed? qualitySpeed = null,
        Speed? qualitySquareCornerSpeed = null,
        Acceleration? qualityAcceleration = null)
    {
        BabystepSpeed = babystepSpeed ?? maxSquareCornerSpeed;
        QualitySpeed = qualitySpeed ?? maxSpeed;
        QualitySquareCornerSpeed = qualitySquareCornerSpeed ?? maxSquareCornerSpeed;
        QualityAcceleration = qualityAcceleration ?? maxAcceleration;
        InstantStopSpeed = instantStopSpeed ?? maxSquareCornerSpeed;
        StopTailDeceleration = stopTailDeceleration ?? maxAcceleration;
        BabystepAcceleration = babystepAcceleration ?? maxAcceleration;
        RotationDistance = rotationDistance;
        Driver = driver;
        FitTolerance = fitTolerance;
        Id = id;
        Name = name;
        BoardId = boardID;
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

    public uint Id { get; init; }
    public string Name { get; init; }
    public int BoardId { get; init; }
    public int FullStepsPerRotation { get; init; }
    public int MicrostepsPerFullStep { get; init; }
    public Speed MaxSpeed { get; init; }
    public Speed MaxSquareCornerSpeed { get; init; }
    public Speed HomingSpeed { get; init; }
    public Acceleration MaxAcceleration { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxSpeed"/>.</remarks>
    public Speed QualitySpeed { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxSquareCornerSpeed"/>.</remarks>
    public Speed QualitySquareCornerSpeed { get; init; }

    /// <inheritdoc />
    /// <remarks>Defaults to <see cref="MaxAcceleration"/>.</remarks>
    public Acceleration QualityAcceleration { get; init; }

    /// <summary>
    /// How far the actuator travels per motor rotation (for a belt, the pulley's circumference).
    /// </summary>
    public Length RotationDistance { get; init; }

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
    public Speed InstantStopSpeed { get; init; }

    /// <summary>
    /// How hard it may slow down in a stop tail, when its board stops mid-move. Defaults to
    /// <see cref="MaxAcceleration"/>.
    /// </summary>
    public Acceleration StopTailDeceleration { get; init; }

    /// <summary>
    /// How hard babysteps speed it up and slow it down. Defaults to <see cref="MaxAcceleration"/>.
    /// </summary>
    public Acceleration BabystepAcceleration { get; init; }

    /// <summary>
    /// The fastest babysteps go (at most <see cref="InstantStopSpeed"/>, checked when it is added, because a board that
    /// stops drops the babysteps it hasn't made yet at once). Defaults to <see cref="MaxSquareCornerSpeed"/>.
    /// </summary>
    public Speed BabystepSpeed { get; init; }

    /// <inheritdoc />
    public StepperLimits Limits => new(
        MaxSpeed.MetersPerSecond * MicrostepsPerUnit,
        MaxSquareCornerSpeed.MetersPerSecond * MicrostepsPerUnit,
        InstantStopSpeed.MetersPerSecond * MicrostepsPerUnit,
        StopTailDeceleration.MetersPerSecondSquared * MicrostepsPerUnit,
        BabystepAcceleration.MetersPerSecondSquared * MicrostepsPerUnit,
        BabystepSpeed.MetersPerSecond * MicrostepsPerUnit);

    /// <inheritdoc />
    /// <remarks>Microsteps per metre.</remarks>
    public double MicrostepsPerUnit => FullStepsPerRotation * MicrostepsPerFullStep / RotationDistance.Meters;

    /// <inheritdoc cref="IActuatorLinear.With(uint?, string?, int?, Speed?, Speed?, Acceleration?)"/>
    /// <param name="id"></param>
    /// <param name="name"></param>
    /// <param name="boardId"></param>
    /// <param name="maxSpeed"></param>
    /// <param name="homingSpeed"></param>
    /// <param name="maxAcceleration"></param>
    /// <returns></returns>
    public IActuatorLinear With(
        uint? id = null,
        string? name = null,
        int? boardId = null,
        Speed? maxSpeed = null,
        Speed? homingSpeed = null,
        Acceleration? maxAcceleration = null)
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
