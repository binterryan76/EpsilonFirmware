using EpsilonCore.Thermal;
using UnitsNet;

namespace EpsilonCore.Tests.Thermal;

/// <summary>
/// Tests for <see cref="Thermistor"/>.
/// </summary>
public class ThermistorTests
{
    /// <summary>
    /// A thermistor built from its beta value has its reference resistance at its reference temperature, and its beta
    /// relation to a second temperature when it has no C coefficient.
    /// </summary>
    [Fact]
    public void BetaModelMatchesItsDefinition()
    {
        Thermistor thermistor = Thermistor.Generic3950;

        Assert.Equal(25, thermistor.TemperatureAt(ElectricResistance.FromOhms(100_000)).DegreesCelsius, 6);
        // R(T) = R0 exp(β (1/T - 1/T0)).
        double expected = 100_000 * Math.Exp(3950 * (1 / 373.15 - 1 / 298.15));
        Assert.Equal(100, thermistor.TemperatureAt(ElectricResistance.FromOhms(expected)).DegreesCelsius, 6);
    }

    /// <summary>
    /// The Semitec 104GT-2 preset is RepRapFirmware's model of it: 100 kΩ at 25 °C, B 4725 and C 7.06e-8.
    /// </summary>
    [Fact]
    public void Semitec104Gt2IsRepRapFirmwaresModel()
    {
        Thermistor thermistor = Thermistor.Semitec104Gt2;

        Assert.Equal(25, thermistor.TemperatureAt(ElectricResistance.FromOhms(100_000)).DegreesCelsius, 6);
        Assert.Equal(1 / 4725.0, thermistor.B, 12);
        Assert.Equal(7.06e-8, thermistor.C, 15);
    }

    /// <summary>
    /// <see cref="Thermistor.ResistanceAt"/> inverts <see cref="Thermistor.TemperatureAt"/>.
    /// </summary>
    [Fact]
    public void ResistanceAtInvertsTemperatureAt()
    {
        foreach (double celsius in (double[])[0, 25, 100, 200, 300])
        {
            Temperature temperature = Temperature.FromDegreesCelsius(celsius);
            ElectricResistance resistance = Thermistor.Semitec104Gt2.ResistanceAt(temperature);
            Assert.Equal(celsius, Thermistor.Semitec104Gt2.TemperatureAt(resistance).DegreesCelsius, 6);
        }
    }

    /// <summary>
    /// A thermistor built from three points passes through all three.
    /// </summary>
    [Fact]
    public void ThreePointsArePassedThrough()
    {
        Thermistor source = Thermistor.Semitec104Gt2;
        Temperature t1 = Temperature.FromDegreesCelsius(25), t2 = Temperature.FromDegreesCelsius(150), t3 = Temperature.FromDegreesCelsius(250);

        Thermistor thermistor = Thermistor.FromThreePoints(
            t1, source.ResistanceAt(t1), t2, source.ResistanceAt(t2), t3, source.ResistanceAt(t3));

        Assert.Equal(source.A, thermistor.A, 9);
        Assert.Equal(source.B, thermistor.B, 9);
        Assert.Equal(source.C, thermistor.C, 12);
    }
}
