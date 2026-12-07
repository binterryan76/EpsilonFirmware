using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// A simple model of every temperature controller's temperature over a program's estimated time, used to estimate
/// how long waiting for a temperature takes. Each controller moves toward its target at its heater's
/// <see cref="Heater.HeatingRate"/>, in both directions (cooling uses the heating rate until cooling rates exist).
/// Not thread safe: owned by one <see cref="RunTimeEstimator"/>.
/// </summary>
/// <param name="measuredTemperature">Returns a thermometer's measured temperature, or null if it has none.
/// Controllers start at it, or at <see cref="Constants.ESTIMATE_START_TEMPERATURE"/>.</param>
public sealed class ThermalEstimate(Func<uint, Temperature?> measuredTemperature)
{
    /// <summary>
    /// Estimated temperature of each temperature controller, in °C, keyed by controller id.
    /// </summary>
    private readonly Dictionary<uint, double> temperaturesCelsius = [];

    /// <summary>
    /// Returns the estimated temperature of a temperature controller, starting it from its thermometer's measured
    /// temperature the first time.
    /// </summary>
    /// <param name="machine">The machine the controller belongs to.</param>
    /// <param name="controllerId">Id of the temperature controller.</param>
    /// <returns>The estimated temperature in °C.</returns>
    public double GetTemperatureCelsius(MachineStatePredicted machine, uint controllerId)
    {
        if (temperaturesCelsius.TryGetValue(controllerId, out double temperature))
            return temperature;

        Temperature start = Constants.ESTIMATE_START_TEMPERATURE;
        if (machine.Entities.TempControllers.TryGetValue(controllerId, out TempController? controller))
            start = measuredTemperature(controller.ThermometerId) ?? start;

        temperaturesCelsius[controllerId] = start.DegreesCelsius;
        return start.DegreesCelsius;
    }

    /// <summary>
    /// Moves every controller toward its target temperature for <paramref name="duration"/>.
    /// </summary>
    /// <param name="machine">The machine during that time, which holds the targets.</param>
    /// <param name="duration">How much time passes.</param>
    public void Advance(MachineStatePredicted machine, Duration duration)
    {
        double seconds = duration.Seconds;
        if (seconds <= 0)
            return;

        foreach ((uint controllerId, TempController controller) in machine.Entities.TempControllers)
        {
            double temperature = GetTemperatureCelsius(machine, controllerId);
            if (!IsHeaterOn(machine, controller))
                continue;

            double target = controller.TargetTemp.DegreesCelsius;
            double step = GetRateCelsiusPerSecond(machine, controller) * seconds;
            temperaturesCelsius[controllerId] = temperature < target
                ? Math.Min(target, temperature + step)
                : Math.Max(target, temperature - step);
        }
    }

    /// <summary>
    /// Estimates how long until a controller's temperature is between <paramref name="min"/> and <paramref name="max"/>.
    /// If its target never brings it into that range, the wait is assumed to last until <paramref name="timeout"/>.
    /// </summary>
    /// <param name="machine">The machine when the wait starts, which holds the target.</param>
    /// <param name="controllerId">Id of the temperature controller.</param>
    /// <param name="min">Lowest temperature that ends the wait.</param>
    /// <param name="max">Highest temperature that ends the wait.</param>
    /// <param name="timeout">The longest the wait can take.</param>
    /// <returns>The estimated wait, at most <paramref name="timeout"/>.</returns>
    public Duration TimeToReach(MachineStatePredicted machine, uint controllerId, Temperature min, Temperature max, Duration timeout)
    {
        if (!machine.Entities.TempControllers.TryGetValue(controllerId, out TempController? controller))
            return timeout;

        double temperature = GetTemperatureCelsius(machine, controllerId);
        double target = IsHeaterOn(machine, controller) ? controller.TargetTemp.DegreesCelsius : temperature;
        double minCelsius = min.DegreesCelsius;
        double maxCelsius = max.DegreesCelsius;

        double distance;
        if (temperature >= minCelsius && temperature <= maxCelsius)
            return Duration.Zero;
        else if (temperature < minCelsius && target >= minCelsius)
            distance = minCelsius - temperature;
        else if (temperature > maxCelsius && target <= maxCelsius)
            distance = temperature - maxCelsius;
        else
            return timeout;

        Duration wait = Duration.FromSeconds(distance / GetRateCelsiusPerSecond(machine, controller));
        return wait < timeout ? wait : timeout;
    }

    /// <summary>
    /// True unless the controller's heater exists and is turned off (cooling isn't modelled yet, so an off heater keeps
    /// its temperature).
    /// </summary>
    /// <param name="machine">The machine the controller belongs to.</param>
    /// <param name="controller">The temperature controller.</param>
    /// <returns>False if the heater is off.</returns>
    private static bool IsHeaterOn(MachineStatePredicted machine, TempController controller) =>
        !machine.Entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater) || heater.Activated;

    /// <summary>
    /// Returns how fast a controller's heater changes temperature.
    /// </summary>
    /// <param name="machine">The machine the controller belongs to.</param>
    /// <param name="controller">The temperature controller.</param>
    /// <returns>The rate in °C/s, always positive.</returns>
    private static double GetRateCelsiusPerSecond(MachineStatePredicted machine, TempController controller)
    {
        TemperatureChangeRate rate = machine.Entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater)
            ? heater.HeatingRate
            : Heater.GetDefaultHeatingRate(HeaterKind.Other);
        return Math.Max(rate.DegreesCelsiusPerSecond, Constants.VERY_SMALL_NUMBER);
    }
}
