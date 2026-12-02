using EpsilonCore.Boards;

namespace EpsilonCore.Thermal;

/// <summary>
/// A temperature sensor. This only holds its configuration; its latest reading is in
/// <see cref="Machines.MeasuredValues.Temperatures"/>, keyed by the thermometer's id.
/// </summary>
/// <param name="Name">Name of the thermometer.</param>
/// <param name="Pin">Pin the thermometer is read from.</param>
public record Thermometer(string Name, IPin Pin);
