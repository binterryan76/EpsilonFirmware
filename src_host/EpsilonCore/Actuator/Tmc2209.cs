using EpsilonCore.Boards;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Actuator;

/// <summary>
/// How a TMC2209 drives its motor's coils: spreadCycle (accurate and strong, audible) or stealthChop (nearly silent,
/// weaker at speed).
/// </summary>
public enum TmcChopperMode
{
    /// <summary>spreadCycle at every speed (Klipper's default for printers).</summary>
    SpreadCycle,

    /// <summary>stealthChop at every speed (the TMC2209's power-up default).</summary>
    StealthChop,
}

/// <summary>
/// One register write to a TMC driver.
/// </summary>
/// <param name="Register">The register's address, 0 to 127.</param>
/// <param name="Value">Its value.</param>
public readonly record struct TmcRegisterWrite(byte Register, uint Value);

/// <summary>
/// The settings of a TMC2209 stepper driver set up over its UART, as part of a <see cref="Tmc2209Driver"/>. The host works out every
/// register (<see cref="Registers"/>): the microstepping from the stepper's
/// <see cref="IStepper.MicrostepsPerFullStep"/>, the current from <see cref="RunCurrent"/>, <see cref="HoldCurrent"/>
/// and <see cref="SenseResistor"/> as Klipper does, and the chopper from <see cref="Mode"/>, with Klipper's defaults
/// for the rest. Adding the stepper (or changing the settings with
/// <see cref="Commands.SetupCommands.ConfigureStepperDriverCommand"/>) sends them in <c>TMC_WRITE</c>s, which the board checks against the driver's write
/// counter; a driver that doesn't answer (it needs motor power for its UART) latches
/// <see cref="Machines.Faults.FaultType.DriverUnreachable"/>.
/// </summary>
/// <param name="UartTx">The board pin that sends to the drivers' shared PDN_UART line (SKR Pico: GPIO8). Added with
/// <see cref="Commands.SetupCommands.AddPinCommand"/> first.</param>
/// <param name="UartRx">The board pin that receives from it (SKR Pico: GPIO9).</param>
/// <param name="Address">The driver's UART address, 0 to 3, set by its MS1 and MS2 pins (SKR Pico: X 0, Y 2, Z 1,
/// E 3).</param>
/// <param name="RunCurrent">The motor's RMS current while it runs.</param>
public sealed record Tmc2209(Pin UartTx, Pin UartRx, byte Address, ElectricCurrent RunCurrent)
{
    /// <summary>GCONF: global configuration.</summary>
    public const byte GCONF = 0x00;

    /// <summary>GSTAT: reset, error and undervoltage flags, cleared by writing 1s.</summary>
    public const byte GSTAT = 0x01;

    /// <summary>IHOLD_IRUN: hold and run current.</summary>
    public const byte IHOLD_IRUN = 0x10;

    /// <summary>TPOWERDOWN: delay before the motor drops to its hold current.</summary>
    public const byte TPOWERDOWN = 0x11;

    /// <summary>TPWMTHRS: the speed above which stealthChop hands over to spreadCycle (0: never).</summary>
    public const byte TPWMTHRS = 0x13;

    /// <summary>CHOPCONF: chopper and microstepping.</summary>
    public const byte CHOPCONF = 0x6C;

    /// <summary>PWMCONF: stealthChop.</summary>
    public const byte PWMCONF = 0x70;

    /// <summary>
    /// The UART rate used unless <see cref="BaudRate"/> is set: 115200 (the driver detects the rate itself).
    /// </summary>
    public const uint DEFAULT_BAUD_RATE = 115200;

    /// <summary>
    /// The sense resistors of BTT's TMC2209 drivers (SKR Pico, Octopus): 0.110 Ω.
    /// </summary>
    public static readonly ElectricResistance DefaultSenseResistor = ElectricResistance.FromOhms(0.110);

    /// <summary>
    /// The current while the motor is at rest, or null for <see cref="RunCurrent"/> (Klipper's default). At most
    /// <see cref="RunCurrent"/>.
    /// </summary>
    public ElectricCurrent? HoldCurrent { get; init; }

    /// <summary>
    /// The driver's sense resistor, which sets how current maps to register values.
    /// </summary>
    public ElectricResistance SenseResistor { get; init; } = DefaultSenseResistor;

    /// <summary>
    /// How the driver drives the coils.
    /// </summary>
    public TmcChopperMode Mode { get; init; } = TmcChopperMode.SpreadCycle;

    /// <summary>
    /// True to let the driver interpolate each microstep to 256 (smoother and quieter at coarse microstepping).
    /// </summary>
    public bool Interpolate { get; init; } = true;

    /// <summary>
    /// The UART's bits per second.
    /// </summary>
    public uint BaudRate { get; init; } = DEFAULT_BAUD_RATE;

    /// <summary>
    /// The most RMS current this driver can be set to with its <see cref="SenseResistor"/>: every current bit set,
    /// with the full-scale sense voltage.
    /// </summary>
    public ElectricCurrent MaxCurrent => CurrentFromBits(31, vsense: false);

    /// <summary>
    /// The registers to write, in order, for a stepper with a given microstepping. GCONF comes last, so the driver
    /// only leaves its VREF current for the register current once that holds the configured current.
    /// </summary>
    /// <param name="microstepsPerFullStep">The stepper's microstepping: a power of two from 1 to 256.</param>
    /// <returns>The writes, or an <see cref="ArgumentException"/> if a setting is out of range.</returns>
    public Result<IReadOnlyList<TmcRegisterWrite>> Registers(int microstepsPerFullStep)
    {
        Result valid = Validate();
        if (valid.IsError)
            return valid.Exception;
        if (microstepsPerFullStep < 1 || microstepsPerFullStep > 256 || (microstepsPerFullStep & (microstepsPerFullStep - 1)) != 0)
            return new ArgumentException($"A TMC2209 microsteps by a power of two from 1 to 256, not {microstepsPerFullStep}.");

        (bool vsense, int runBits, int holdBits) = CurrentBits();
        bool stealth = Mode == TmcChopperMode.StealthChop;

        // GCONF: the current from the registers, not the VREF pin; the UART, not PDN, controls power down; the
        // microstepping from CHOPCONF, not MS1 and MS2 (which are the address); filtered step pulses.
        uint gconf = (stealth ? 0u : 1u << 2) | (1u << 6) | (1u << 7) | (1u << 8);

        // CHOPCONF, Klipper's defaults: TOFF 3, HSTRT 5, HEND 0, TBL 2.
        uint mres = (uint)(8 - (int)Math.Log2(microstepsPerFullStep));
        uint chopconf = 3u | (5u << 4) | (0u << 7) | (2u << 15) | ((vsense ? 1u : 0u) << 17) | (mres << 24) |
            ((Interpolate ? 1u : 0u) << 28);

        // IHOLD_IRUN: IHOLDDELAY 8, as Klipper.
        uint iholdIrun = (uint)holdBits | ((uint)runBits << 8) | (8u << 16);

        // PWMCONF, Klipper's stealthChop defaults: PWM_OFS 36, PWM_GRAD 14, PWM_FREQ 1, autoscale and autograd,
        // PWM_REG 8, PWM_LIM 12.
        uint pwmconf = 36u | (14u << 8) | (1u << 16) | (1u << 18) | (1u << 19) | (8u << 24) | (12u << 28);

        // GCONF goes last: it moves the current from the VREF pin to IHOLD_IRUN and CHOPCONF, whose power-up values
        // are the most current the driver gives (IRUN 31), and the driver may already be enabled while it is set up.
        return new List<TmcRegisterWrite>
        {
            new(GSTAT, 0b111),
            new(CHOPCONF, chopconf),
            new(IHOLD_IRUN, iholdIrun),
            new(TPOWERDOWN, 20),
            new(TPWMTHRS, 0),
            new(PWMCONF, pwmconf),
            new(GCONF, gconf),
        };
    }

    /// <summary>
    /// Checks the settings that don't depend on the stepper: the address, sense resistor, currents and UART rate.
    /// </summary>
    /// <returns><see cref="Result.Success"/>, or an <see cref="ArgumentException"/> naming the setting out of range.</returns>
    public Result Validate()
    {
        if (Address > 3)
            return new ArgumentException($"A TMC2209's UART address is 0 to 3, not {Address}.");
        if (!(SenseResistor > ElectricResistance.Zero))
            return new ArgumentException("A TMC2209's sense resistor must be above 0 Ω.");
        if (!(RunCurrent > ElectricCurrent.Zero))
            return new ArgumentException("A TMC2209's run current must be above 0 A.");
        if (RunCurrent > MaxCurrent * 1.01)
            return new ArgumentException(
                $"A TMC2209 with a {SenseResistor.Ohms:0.###} Ω sense resistor reaches at most {MaxCurrent.Amperes:0.###} A, not {RunCurrent.Amperes:0.###} A.");
        if (HoldCurrent is ElectricCurrent hold && hold < ElectricCurrent.Zero)
            return new ArgumentException("A TMC2209's hold current can't be negative.");
        if (BaudRate < 9600 || BaudRate > 500000)
            return new ArgumentException($"A TMC2209's UART runs at 9600 to 500000 bits per second, not {BaudRate}.");
        return Result.Success;
    }

    /// <summary>
    /// The current settings, as Klipper chooses them: the low sense voltage (VSENSE) unless the high one gets nearer
    /// the run current, then the current scale (CS, 0 to 31) nearest each current.
    /// </summary>
    /// <returns>Whether VSENSE is set, IRUN and IHOLD.</returns>
    public (bool Vsense, int Run, int Hold) CurrentBits()
    {
        double run = RunCurrent.Amperes;
        double hold = Math.Min((HoldCurrent ?? RunCurrent).Amperes, run);
        bool vsense = true;
        int irun = Bits(run, vsense: true);
        if (irun == 31)
        {
            double low = CurrentFromBits(irun, vsense: true).Amperes;
            if (low < run)
            {
                int irunHigh = Bits(run, vsense: false);
                double high = CurrentFromBits(irunHigh, vsense: false).Amperes;
                if (Math.Abs(run - high) < Math.Abs(run - low))
                {
                    vsense = false;
                    irun = irunHigh;
                }
            }
        }
        return (vsense, irun, Bits(hold, vsense));
    }

    /// <summary>
    /// The RMS current a current scale gives.
    /// </summary>
    /// <param name="bits">The current scale, 0 to 31.</param>
    /// <param name="vsense">True for the low sense voltage (0.18 V), false for the high one (0.32 V).</param>
    /// <returns>The current.</returns>
    public ElectricCurrent CurrentFromBits(int bits, bool vsense) =>
        ElectricCurrent.FromAmperes((bits + 1) * SenseVoltage(vsense) / (32 * (SenseResistor.Ohms + 0.020) * Math.Sqrt(2)));

    /// <summary>
    /// Describes why a <c>TMC_WRITE</c> failed, from the detail of a <c>DRIVER_UNREACHABLE</c> fault report: the
    /// register in bits 0 to 7, then a 16 bit record per attempt from bits 8, 24 and 40 (the board's
    /// <c>tmc::Write::failure_detail()</c>).
    /// </summary>
    /// <param name="detail">The fault report's detail.</param>
    /// <returns>The description, such as "register 0x01 (GSTAT); attempt 1: reading IFCNT before the write, no
    /// complete answer in time (4 of 12 bytes)".</returns>
    public static string DescribeWriteFailure(long detail)
    {
        byte register = (byte)(detail & 0xFF);
        string name = register switch
        {
            GCONF => "GCONF",
            GSTAT => "GSTAT",
            IHOLD_IRUN => "IHOLD_IRUN",
            TPOWERDOWN => "TPOWERDOWN",
            TPWMTHRS => "TPWMTHRS",
            CHOPCONF => "CHOPCONF",
            PWMCONF => "PWMCONF",
            _ => "unknown",
        };
        List<string> parts = [$"register 0x{register:X2} ({name})"];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int record = (int)((detail >> (8 + 16 * attempt)) & 0xFFFF);
            int phase = record & 0x3;
            int failure = (record >> 2) & 0x3;
            int received = (record >> 4) & 0x1F;
            int extra = (record >> 9) & 0x7F;
            if (record == 0 && attempt > 0)
                break;
            (string phaseText, int expected) = phase switch
            {
                0 => ("reading IFCNT before the write", 12),
                1 => ("sending the write", 8),
                _ => ("reading IFCNT after the write", 12),
            };
            string why = failure switch
            {
                0 => $"no complete answer in time ({received} of {expected} bytes)",
                1 => $"the echo differs from what was sent at byte {extra}",
                2 => "a bad reply (" + extra switch
                {
                    1 => "no sync byte",
                    2 => "wrong reply address",
                    3 => "another register",
                    4 => "CRC mismatch",
                    _ => $"problem {extra}",
                } + ")",
                _ => $"IFCNT rose by {extra} instead of 1, so the driver didn't take the write",
            };
            parts.Add($"attempt {attempt + 1}: {phaseText}, {why}");
        }
        return string.Join("; ", parts);
    }

    /// <summary>
    /// The current scale nearest a current.
    /// </summary>
    /// <param name="amperes">The RMS current.</param>
    /// <param name="vsense">The sense voltage setting.</param>
    /// <returns>The scale, 0 to 31.</returns>
    private int Bits(double amperes, bool vsense) =>
        Math.Clamp((int)(32 * (SenseResistor.Ohms + 0.020) * amperes * Math.Sqrt(2) / SenseVoltage(vsense) + 0.5) - 1, 0, 31);

    /// <summary>
    /// The full-scale sense voltage, as Klipper uses it.
    /// </summary>
    /// <param name="vsense">True for the low setting.</param>
    /// <returns>Volts.</returns>
    private static double SenseVoltage(bool vsense) => vsense ? 0.18 : 0.32;
}
