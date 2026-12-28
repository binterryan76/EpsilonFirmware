using EpsilonCore.Machines;
using EpsilonCore.Units;
using UnitsNet;

namespace EpsilonCore.Thermal;

/// <summary>
/// The gains of a temperature controller's PID loop. The board gives its heater a power from 0 to 1:
/// <see cref="Kp"/> × error + <see cref="Ki"/> × the error's integral - <see cref="Kd"/> × the rate the temperature
/// rises (smoothed over 2 s). Marlin's and Klipper's values (<c>M301</c>, <c>pid_Kp</c>) are on a 0 to 255 scale:
/// convert them with <see cref="FromMarlin"/>.
/// </summary>
/// <param name="Kp">Power per kelvin of error.</param>
/// <param name="Ki">Power per kelvin second of error.</param>
/// <param name="Kd">Power per kelvin per second the temperature rises.</param>
public record PidGains(double Kp, double Ki, double Kd)
{
    /// <summary>
    /// Klipper's example gains for a 40 W hotend (Kp 22.2, Ki 1.08, Kd 114). A starting point until the heater is tuned.
    /// </summary>
    public static PidGains TypicalHotend { get; } = FromMarlin(22.2, 1.08, 114);

    /// <summary>
    /// Converts Marlin's or Klipper's gains, which give power on a 0 to 255 scale.
    /// </summary>
    /// <param name="kp">Kp, as <c>M301 P</c> or Klipper's <c>pid_Kp</c>.</param>
    /// <param name="ki">Ki (per second), as <c>M301 I</c> or Klipper's <c>pid_Ki</c>.</param>
    /// <param name="kd">Kd (seconds), as <c>M301 D</c> or Klipper's <c>pid_Kd</c>.</param>
    /// <returns>The gains for a power from 0 to 1.</returns>
    public static PidGains FromMarlin(double kp, double ki, double kd) => new(kp / 255, ki / 255, kd / 255);
}

/// <summary>
/// How the board checks that a heater heats as it should (Klipper's <c>verify_heater</c>). While the heater is on and
/// more than <see cref="Hysteresis"/> below its target, it must gain <see cref="HeatingGain"/> every
/// <see cref="GainTime"/>; once it stops gaining, or after it has reached its target, the kelvin seconds it spends
/// below target - hysteresis may only add up to <see cref="MaxErrorKelvinSeconds"/>. Otherwise the board faults with
/// <see cref="Machines.Faults.FaultType.HeaterUnreachable"/> or <see cref="Machines.Faults.FaultType.HeaterRunaway"/>.
/// </summary>
/// <param name="Hysteresis">How far below its target the heater may be without being checked.</param>
/// <param name="MaxErrorKelvinSeconds">Kelvin seconds below target - hysteresis before the board faults.</param>
/// <param name="GainTime">How long the heater may take to gain <paramref name="HeatingGain"/> while heating.</param>
/// <param name="HeatingGain">How much it must gain in that time.</param>
public record HeaterVerification(TemperatureDelta Hysteresis, double MaxErrorKelvinSeconds, Duration GainTime, TemperatureDelta HeatingGain)
{
    /// <summary>
    /// Klipper's defaults for a hotend: 5 K, 120 K·s, 2 K every 20 s.
    /// </summary>
    public static HeaterVerification Hotend { get; } = new(TemperatureDelta.FromKelvins(5), 120, Duration.FromSeconds(20), TemperatureDelta.FromKelvins(2));

    /// <summary>
    /// Klipper's defaults for a heated bed: 5 K, 120 K·s, 2 K every 60 s.
    /// </summary>
    public static HeaterVerification Bed { get; } = new(TemperatureDelta.FromKelvins(5), 120, Duration.FromSeconds(60), TemperatureDelta.FromKelvins(2));
}

/// <summary>
/// A temperature controller: the board holds a <see cref="Heater"/> at a target temperature, measured by a
/// <see cref="Thermometer"/> on the same board, with a PID loop. Added with
/// <see cref="Commands.SetupCommands.AddTempControllerCommand"/> (which sets <see cref="Id"/> and
/// <see cref="BoardId"/>); <see cref="Commands.ThermalCommands.SetTargetTempCommand"/> turns its heater on.
/// </summary>
public record TempController : IEntity
{
    /// <summary>
    /// Creates a temperature controller.
    /// </summary>
    /// <param name="name">Name of the controller.</param>
    /// <param name="heaterId">Id of the heater it drives.</param>
    /// <param name="thermometerId">Id of the thermometer it reads.</param>
    /// <param name="maxTargetTemp">The highest target it accepts.</param>
    /// <param name="pid">Its PID gains.</param>
    public TempController(string name, uint heaterId, uint thermometerId, Temperature maxTargetTemp, PidGains pid)
    {
        Name = name;
        HeaterId = heaterId;
        ThermometerId = thermometerId;
        MaxTargetTemp = maxTargetTemp;
        Pid = pid;
        TargetTemp = DefaultUnits.RoomTemp;
    }

    /// <inheritdoc />
    public uint Id { get; init; }

    /// <inheritdoc />
    public string Name { get; init; }

    /// <summary>
    /// Id of the board that runs it: its heater's and thermometer's board. Set when it is added.
    /// </summary>
    public uint BoardId { get; init; }

    /// <summary>
    /// Id of the heater it drives.
    /// </summary>
    public uint HeaterId { get; init; }

    /// <summary>
    /// Id of the thermometer it reads.
    /// </summary>
    public uint ThermometerId { get; init; }

    /// <summary>
    /// The highest target it accepts, offsets included.
    /// </summary>
    public Temperature MaxTargetTemp { get; init; }

    /// <summary>
    /// Its PID gains.
    /// </summary>
    public PidGains Pid { get; init; }

    /// <summary>
    /// The most power the heater gets, from 0 to 1. Lower it for a heater too strong for its supply or its hotend.
    /// </summary>
    public double MaxPower { get; init; } = 1;

    /// <summary>
    /// How long one cycle of the heater's software PWM takes.
    /// </summary>
    public Duration PwmPeriod { get; init; } = Duration.FromMilliseconds(100);

    /// <summary>
    /// Below this while its heater is on, the board takes the thermistor as disconnected and faults
    /// (<see cref="Machines.Faults.FaultType.ThermistorOpen"/>).
    /// </summary>
    public Temperature MinTemp { get; init; } = Temperature.FromDegreesCelsius(0);

    /// <summary>
    /// Above this, heater on or off, the board faults (<see cref="Machines.Faults.FaultType.HeaterRunaway"/>), or null
    /// for <see cref="MaxTargetTemp"/> + 15 K.
    /// </summary>
    public Temperature? MaxTempOverride { get; init; }

    /// <summary>
    /// The temperature above which the board faults: <see cref="MaxTempOverride"/>, or <see cref="MaxTargetTemp"/> + 15 K.
    /// </summary>
    public Temperature MaxTemp => MaxTempOverride ?? MaxTargetTemp + TemperatureDelta.FromKelvins(15);

    /// <summary>
    /// How the board checks that the heater heats.
    /// </summary>
    public HeaterVerification Verification { get; init; } = HeaterVerification.Hotend;

    /// <summary>
    /// The target temperature, while its heater is on (see <see cref="Heater.Activated"/>).
    /// </summary>
    public Temperature TargetTemp { get; init; }

    /// <summary>
    /// Returns the command that would add this temperature controller again as it is configured, with its target back at room temperature (its heater starts off). For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddTempControllerCommand ToSetupCommand() => new(this with { TargetTemp = Units.DefaultUnits.RoomTemp });
}
