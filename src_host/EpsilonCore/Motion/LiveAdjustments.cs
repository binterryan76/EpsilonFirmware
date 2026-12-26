using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion;

/// <summary>
/// Adjustments made while the machine is running that apply on top of commands that were already planned: babysteps,
/// the speed factor and temperature offsets. This is mutable measured-style state: it is never reverted when commands
/// are cancelled. Babysteps are cleared by an emergency stop because the board loses its positions; the speed factor
/// and temperature offsets are kept. Thread safe.
///
/// The speed factor works in two parts (see the "Live adjustments" architecture decision): moves are planned at
/// <see cref="SpeedFactor"/>, and moves that were already sent or are about to run (the frozen window) are slowed by the
/// boards' virtual clock, <see cref="TimeScale"/>, until the first move planned at the new factor starts.
/// </summary>
public class LiveAdjustments
{
    private readonly Lock syncRoot = new();
    private ImmutableDictionary<uint, Length> offsetsLinear = ImmutableDictionary<uint, Length>.Empty;
    private ImmutableDictionary<uint, Angle> offsetsRotational = ImmutableDictionary<uint, Angle>.Empty;
    private ImmutableDictionary<uint, TemperatureDelta> temperatureOffsets = ImmutableDictionary<uint, TemperatureDelta>.Empty;
    private double speedFactor = 1.0;
    private double timeScale = 1.0;

    /// <summary>
    /// The user's speed factor S: every move's requested speed is multiplied by it when the move is planned.
    /// 1 is the programmed speed. Changed with <see cref="Commands.ImmediateCommands.SetSpeedFactorImmediateCommand"/>.
    /// </summary>
    public double SpeedFactor => Volatile.Read(ref speedFactor);

    /// <summary>
    /// The rate k (at most 1) the boards' virtual clocks run at, as last sent by the host. Below 1 while moves planned
    /// at a higher speed factor than <see cref="SpeedFactor"/> are still running. Written by the engine's I/O thread.
    /// </summary>
    public double TimeScale => Volatile.Read(ref timeScale);

    /// <summary>
    /// Temperature offset of each heater, keyed by heater id. While the heater is activated the board adds it to the
    /// heater's temperature controller target and to wait-for-temperature ranges, clamped to the controller's maximum.
    /// </summary>
    public IImmutableDictionary<uint, TemperatureDelta> TemperatureOffsets => temperatureOffsets;

    /// <summary>
    /// Total babystep offset of each linear actuator, keyed by actuator id.
    /// </summary>
    public IImmutableDictionary<uint, Length> ActuatorOffsetsLinear => offsetsLinear;

    /// <summary>
    /// Total babystep offset of each rotational actuator, keyed by actuator id.
    /// </summary>
    public IImmutableDictionary<uint, Angle> ActuatorOffsetsRotational => offsetsRotational;

    /// <summary>
    /// Adds to the offset of a linear actuator.
    /// </summary>
    /// <param name="actuatorLinearId">Id of the linear actuator.</param>
    /// <param name="offset">How far to shift the actuator.</param>
    public void AddOffset(uint actuatorLinearId, Length offset)
    {
        lock (syncRoot)
            offsetsLinear = offsetsLinear.SetItem(actuatorLinearId,
                offsetsLinear.GetValueOrDefault(actuatorLinearId, Length.Zero) + offset);
    }

    /// <summary>
    /// Adds to the offset of a rotational actuator.
    /// </summary>
    /// <param name="actuatorRotationalId">Id of the rotational actuator.</param>
    /// <param name="offset">How far to shift the actuator.</param>
    public void AddOffset(uint actuatorRotationalId, Angle offset)
    {
        lock (syncRoot)
            offsetsRotational = offsetsRotational.SetItem(actuatorRotationalId,
                offsetsRotational.GetValueOrDefault(actuatorRotationalId, Angle.Zero) + offset);
    }

    /// <summary>
    /// Sets the speed factor. Called by the engine's I/O thread when it handles a
    /// <see cref="Commands.ImmediateCommands.SetSpeedFactorImmediateCommand"/>.
    /// </summary>
    /// <param name="factor">The new speed factor. Must be positive.</param>
    internal void SetSpeedFactor(double factor) => Volatile.Write(ref speedFactor, factor);

    /// <summary>
    /// Records the boards' virtual clock rate. Called by the engine's I/O thread.
    /// </summary>
    /// <param name="scale">The rate k, from <see cref="Helpers.Constants.MIN_TIME_SCALE"/> to 1.</param>
    internal void SetTimeScale(double scale) => Volatile.Write(ref timeScale, scale);

    /// <summary>
    /// Sets the temperature offset of a heater, replacing its previous offset.
    /// </summary>
    /// <param name="heaterId">Id of the heater.</param>
    /// <param name="offset">The offset. Zero removes it.</param>
    public void SetTemperatureOffset(uint heaterId, TemperatureDelta offset)
    {
        lock (syncRoot)
            temperatureOffsets = offset.Kelvins == 0
                ? temperatureOffsets.Remove(heaterId)
                : temperatureOffsets.SetItem(heaterId, offset);
    }

    /// <summary>
    /// Removes every babystep offset. The speed factor and temperature offsets are kept.
    /// </summary>
    public void Clear()
    {
        lock (syncRoot)
        {
            offsetsLinear = ImmutableDictionary<uint, Length>.Empty;
            offsetsRotational = ImmutableDictionary<uint, Angle>.Empty;
        }
    }
}
