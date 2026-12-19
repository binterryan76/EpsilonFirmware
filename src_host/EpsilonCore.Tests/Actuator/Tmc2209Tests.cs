using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using UnitsNet;

namespace EpsilonCore.Tests.Actuator;

/// <summary>
/// Tests for the register values <see cref="Tmc2209"/> works out.
/// </summary>
public class Tmc2209Tests
{
    /// <summary>
    /// 0.8 A on a 0.110 Ω sense resistor uses the low sense voltage with a current scale of 25 (Klipper's choice), and
    /// 16 microsteps with spreadCycle give the expected GCONF and CHOPCONF, with GCONF written last.
    /// </summary>
    [Fact]
    public void RegistersMatchKlipper()
    {
        IReadOnlyList<TmcRegisterWrite> writes = Driver(0.8).Registers(16).Value!;

        Assert.Equal(
        [
            new TmcRegisterWrite(Tmc2209.GSTAT, 0x7),
            new TmcRegisterWrite(Tmc2209.CHOPCONF, 0x14030053),
            new TmcRegisterWrite(Tmc2209.IHOLD_IRUN, 0x81919),
            new TmcRegisterWrite(Tmc2209.TPOWERDOWN, 20),
            new TmcRegisterWrite(Tmc2209.TPWMTHRS, 0),
            new TmcRegisterWrite(Tmc2209.PWMCONF, 0xC80D0E24),
            new TmcRegisterWrite(Tmc2209.GCONF, 0x1C4),
        ], writes);
    }

    /// <summary>
    /// A current the low sense voltage can't reach uses the high one, if that gets nearer: 1.5 A gives a scale of 27.
    /// A lower hold current gets its own scale with the same sense voltage.
    /// </summary>
    [Fact]
    public void HighCurrentsUseTheHighSenseVoltage()
    {
        Assert.Equal((false, 27, 27), Driver(1.5).CurrentBits());
        Assert.Equal((true, 25, 12), (Driver(0.8) with { HoldCurrent = ElectricCurrent.FromAmperes(0.4) }).CurrentBits());
        Assert.Equal(1.7406, Driver(0.8).MaxCurrent.Amperes, 3);
    }

    /// <summary>
    /// stealthChop clears GCONF's spreadCycle bit, and the microstepping sets CHOPCONF's MRES (256 is 0, 1 is 8).
    /// </summary>
    [Fact]
    public void ModeAndMicrostepsSetTheirBits()
    {
        uint gconf = (Driver(0.8) with { Mode = TmcChopperMode.StealthChop }).Registers(16).Value!
            .Single(write => write.Register == Tmc2209.GCONF).Value;
        Assert.Equal(0u, gconf & (1u << 2));
        foreach ((int microsteps, uint mres) in new[] { (256, 0u), (16, 4u), (1, 8u) })
            Assert.Equal(mres, (Driver(0.8).Registers(microsteps).Value!.Single(write => write.Register == Tmc2209.CHOPCONF).Value >> 24) & 0xF);
    }

    /// <summary>
    /// Settings the driver can't take are refused: a current above what its sense resistor allows, a microstepping
    /// that isn't a power of two, and an address above 3.
    /// </summary>
    [Fact]
    public void BadSettingsAreRefused()
    {
        Assert.True(Driver(3).Registers(16).IsError);
        Assert.True(Driver(0.8).Registers(12).IsError);
        Assert.True((Driver(0.8) with { Address = 4 }).Registers(16).IsError);
        Assert.True(Driver(0).Registers(16).IsError);
    }

    /// <summary>
    /// A failed write's detail reads back as the register and each attempt's phase, failure and bytes received.
    /// </summary>
    [Fact]
    public void WriteFailuresAreDescribed()
    {
        // Attempt 1: reading IFCNT before, timed out with 4 bytes. Attempt 2: after the write, a CRC mismatch with 12
        // bytes. Attempt 3: after the write, IFCNT rose by 0.
        long Record(int phase, int failure, int received, int extra) => phase | (failure << 2) | (received << 4) | (extra << 9);
        long detail = Tmc2209.GSTAT | (Record(0, 0, 4, 0) << 8) | (Record(2, 2, 12, 4) << 24) | (Record(2, 3, 12, 0) << 40);

        Assert.Equal(
            "register 0x01 (GSTAT); attempt 1: reading IFCNT before the write, no complete answer in time (4 of 12 bytes); " +
            "attempt 2: reading IFCNT after the write, a bad reply (CRC mismatch); " +
            "attempt 3: reading IFCNT after the write, IFCNT rose by 0 instead of 1, so the driver didn't take the write",
            Tmc2209.DescribeWriteFailure(detail));
    }

    /// <summary>
    /// A driver at address 0 on GPIO8 and GPIO9.
    /// </summary>
    /// <param name="amperes">Its run current.</param>
    /// <returns>The driver.</returns>
    private static Tmc2209 Driver(double amperes) =>
        new(TestMachines.OutputPin(8), new Pin("GPIO9", "UART RX", boardId: 0, isOutput: false, isDigital: true), 0,
            ElectricCurrent.FromAmperes(amperes));
}
