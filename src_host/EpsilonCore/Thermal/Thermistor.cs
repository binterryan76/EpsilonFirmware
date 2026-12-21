using UnitsNet;

namespace EpsilonCore.Thermal;

/// <summary>
/// An NTC thermistor, described by the Steinhart-Hart equation 1/T = A + B ln(R) + C ln(R)³ (T in kelvin, R in
/// ohms). The board works out temperatures from it (<c>CONFIG_THERMISTOR</c>). Build one with <see cref="FromBeta"/>
/// (a datasheet's beta value, or RepRapFirmware's <c>M308 T B C</c>) or <see cref="FromThreePoints"/> (three
/// temperature and resistance pairs, as Klipper's custom thermistors take).
/// </summary>
/// <param name="A">The Steinhart-Hart A coefficient, in 1/K.</param>
/// <param name="B">The Steinhart-Hart B coefficient, in 1/K.</param>
/// <param name="C">The Steinhart-Hart C coefficient, in 1/K.</param>
public record Thermistor(double A, double B, double C)
{
    /// <summary>
    /// A Semitec 104GT-2 (the E3D V6's and many other hotends' thermistor): RepRapFirmware's
    /// <c>T100000 B4725 C7.06e-8</c>.
    /// </summary>
    public static Thermistor Semitec104Gt2 { get; } =
        FromBeta(ElectricResistance.FromOhms(100_000), Temperature.FromDegreesCelsius(25), 4725, 7.06e-8);

    /// <summary>
    /// A generic 100 kΩ NTC with a beta of 3950 (common on heated beds and cheap hotends).
    /// </summary>
    public static Thermistor Generic3950 { get; } =
        FromBeta(ElectricResistance.FromOhms(100_000), Temperature.FromDegreesCelsius(25), 3950);

    /// <summary>
    /// Builds a thermistor from its resistance at a reference temperature and its beta value, with RepRapFirmware's
    /// optional C coefficient: 1/T = 1/T0 + ln(R/R0)/β + C (ln(R)³ - ln(R0)³).
    /// </summary>
    /// <param name="resistanceAtReference">Its resistance at <paramref name="referenceTemperature"/> (R0, usually 100 kΩ).</param>
    /// <param name="referenceTemperature">The reference temperature (T0, usually 25 °C).</param>
    /// <param name="beta">Its beta value, in kelvin (from the datasheet, usually the 25/85 °C or 25/100 °C one).</param>
    /// <param name="c">The Steinhart-Hart C coefficient, 0 for the plain beta model.</param>
    /// <returns>The thermistor.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The resistance, temperature or beta isn't positive.</exception>
    public static Thermistor FromBeta(ElectricResistance resistanceAtReference, Temperature referenceTemperature, double beta, double c = 0)
    {
        if (resistanceAtReference.Ohms <= 0 || referenceTemperature.Kelvins <= 0 || beta <= 0)
            throw new ArgumentOutOfRangeException(nameof(beta), "The resistance, reference temperature and beta must be positive.");
        double logR0 = Math.Log(resistanceAtReference.Ohms);
        double b = 1 / beta;
        return new Thermistor(1 / referenceTemperature.Kelvins - b * logR0 - c * logR0 * logR0 * logR0, b, c);
    }

    /// <summary>
    /// Builds a thermistor that has exactly these resistances at these temperatures.
    /// </summary>
    /// <param name="t1">The first temperature.</param>
    /// <param name="r1">The resistance at <paramref name="t1"/>.</param>
    /// <param name="t2">The second temperature.</param>
    /// <param name="r2">The resistance at <paramref name="t2"/>.</param>
    /// <param name="t3">The third temperature.</param>
    /// <param name="r3">The resistance at <paramref name="t3"/>.</param>
    /// <returns>The thermistor.</returns>
    /// <exception cref="ArgumentException">The points are not three different temperatures with different resistances.</exception>
    public static Thermistor FromThreePoints(
        Temperature t1, ElectricResistance r1,
        Temperature t2, ElectricResistance r2,
        Temperature t3, ElectricResistance r3)
    {
        double l1 = Math.Log(r1.Ohms), l2 = Math.Log(r2.Ohms), l3 = Math.Log(r3.Ohms);
        double y1 = 1 / t1.Kelvins, y2 = 1 / t2.Kelvins, y3 = 1 / t3.Kelvins;
        double g2 = (y2 - y1) / (l2 - l1);
        double g3 = (y3 - y1) / (l3 - l1);
        double c = (g3 - g2) / (l3 - l2) / (l1 + l2 + l3);
        double b = g2 - c * (l1 * l1 + l1 * l2 + l2 * l2);
        double a = y1 - (b + l1 * l1 * c) * l1;
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || b == 0)
            throw new ArgumentException("A thermistor needs three different temperatures with different resistances.");
        return new Thermistor(a, b, c);
    }

    /// <summary>
    /// Returns the temperature at a resistance.
    /// </summary>
    /// <param name="resistance">The thermistor's resistance (positive).</param>
    /// <returns>The temperature.</returns>
    public Temperature TemperatureAt(ElectricResistance resistance)
    {
        double log = Math.Log(resistance.Ohms);
        return Temperature.FromKelvins(1 / (A + B * log + C * log * log * log));
    }

    /// <summary>
    /// Returns the resistance at a temperature (the inverse of <see cref="TemperatureAt"/>).
    /// </summary>
    /// <param name="temperature">The temperature (above 0 K).</param>
    /// <returns>The resistance.</returns>
    public ElectricResistance ResistanceAt(Temperature temperature)
    {
        double target = 1 / temperature.Kelvins;
        double log = (target - A) / B;
        for (int i = 0; i < 20 && C != 0; i++)
            log -= (A + B * log + C * log * log * log - target) / (B + 3 * C * log * log);
        return ElectricResistance.FromOhms(Math.Exp(log));
    }
}
