using EpsilonCore.Boards;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using UnitsNet;

namespace EpsilonCore.Probing;

/// <summary>
/// A Z probe: a switch on the toolhead that triggers when it touches the bed, used to measure the bed's height
/// (<see cref="Commands.MotionCommands.ProbeCommand"/>) for a <see cref="Motion.Compensation.BedMesh"/>. Unlike an
/// endstop it doesn't set a position, it measures one. Added with <see cref="Commands.SetupCommands.AddZProbeCommand"/>.
/// </summary>
/// <param name="Name">Name used in messages about the probe.</param>
/// <param name="Pin">The pin it is read from; its board must drive every stepper that moves while probing.</param>
/// <param name="AxisIdX">Id of the X axis (<see cref="AxisLinear"/>) the probe's offset is along.</param>
/// <param name="AxisIdY">Id of the Y axis the probe's offset is along.</param>
/// <param name="AxisIdZ">Id of the Z axis probing moves down and measures.</param>
public record ZProbe(
    string Name,
    IPin Pin,
    uint AxisIdX,
    uint AxisIdY,
    uint AxisIdZ)
    : IEntity
{
    /// <summary>
    /// <see cref="Debounce"/> when it isn't set: 1 ms, like an endstop's.
    /// </summary>
    public static readonly Duration DefaultDebounce = Endstop.DefaultDebounce;

    /// <summary>
    /// <see cref="Speed"/> when it isn't set: 5 mm/s.
    /// </summary>
    public static readonly UnitsNet.Speed DefaultSpeed = UnitsNet.Speed.FromMillimetersPerSecond(5);

    /// <summary>
    /// <see cref="Acceleration"/> when it isn't set: 100 mm/s².
    /// </summary>
    public static readonly UnitsNet.Acceleration DefaultAcceleration = UnitsNet.Acceleration.FromMillimetersPerSecondSquared(100);

    /// <inheritdoc />
    public uint Id { get; internal init; } = 0;

    /// <summary>
    /// True if the pin reads low when the probe is triggered.
    /// </summary>
    public bool Inverted { get; init; }

    /// <summary>
    /// How long the probe must read triggered without a break before probing stops (0 to
    /// <see cref="Endstop.MaxDebounce"/>). Where the probe was when it started reading triggered is what is measured,
    /// so this only adds travel after the touch.
    /// </summary>
    public Duration Debounce { get; init; } = DefaultDebounce;

    /// <summary>
    /// Where the probe touches the bed relative to the nozzle, along X.
    /// </summary>
    public Length OffsetX { get; init; } = Length.Zero;

    /// <summary>
    /// Where the probe touches the bed relative to the nozzle, along Y.
    /// </summary>
    public Length OffsetY { get; init; } = Length.Zero;

    /// <summary>
    /// The nozzle's height above the bed when the probe triggers (Klipper's <c>z_offset</c>): a measured bed height
    /// is the nozzle's physical Z at the trigger less this.
    /// </summary>
    public Length ZOffset { get; init; } = Length.Zero;

    /// <summary>
    /// How fast the nozzle moves down while probing. Slow enough for the steppers to stop at once.
    /// </summary>
    public UnitsNet.Speed Speed { get; init; } = DefaultSpeed;

    /// <summary>
    /// How fast probing speeds up to <see cref="Speed"/>.
    /// </summary>
    public UnitsNet.Acceleration Acceleration { get; init; } = DefaultAcceleration;
}
