using EpsilonCore.Commands;
using EpsilonCore.Tests.Fakes;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Thermal;

/// <summary>
/// Tests of the firmware's temperature controlled fans (<c>CONFIG_TEMPERATURE_FAN</c>, <c>src_mcu/core/src/firmware.cpp</c>)
/// and its saved settings on a simulated board driven by hand, without the host: setup messages go straight into its
/// buffer, its clock is advanced by hand, and <see cref="NativeBoard.Start"/> simulates a power cycle, which keeps the
/// simulated flash.
/// </summary>
public sealed class TemperatureFanTests : IDisposable
{
    /// <summary>
    /// The thermistor's analog input.
    /// </summary>
    private const byte THERMISTOR_PIN = 26;

    /// <summary>
    /// The fan's digital output.
    /// </summary>
    private const byte FAN_PIN = 8;

    /// <summary>
    /// The board's clock rate, as <see cref="TestMachines.Identity"/> reports.
    /// </summary>
    private const ulong TICKS_PER_SECOND = FakeBoard.CLOCK_HZ;

    /// <summary>
    /// How far the clock moves per poll: 5 ms, the firmware's thermistor sample period.
    /// </summary>
    private const ulong POLL_TICKS = TICKS_PER_SECOND / 200;

    /// <summary>
    /// The temperature at which the fan switches on.
    /// </summary>
    private static readonly Temperature OnAbove = Temperature.FromDegreesCelsius(50);

    /// <summary>
    /// How far below <see cref="OnAbove"/> it switches off.
    /// </summary>
    private static readonly TemperatureDelta Hysteresis = TemperatureDelta.FromKelvins(5);

    private readonly int handle;

    /// <summary>
    /// Creates and starts a simulated board with nothing saved.
    /// </summary>
    public TemperatureFanTests()
    {
        lock (NativeBoard.BoardLock)
        {
            handle = NativeBoard.Create((uint)TICKS_PER_SECOND);
            Assert.True(handle >= 0);
            NativeBoard.Start(handle, 1);
        }
    }

    /// <summary>
    /// Frees the simulated board.
    /// </summary>
    public void Dispose()
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.Destroy(handle);
    }

    /// <summary>
    /// The fan switches on at its temperature, stays on until the thermistor reads more than the hysteresis below it,
    /// and an inverted fan drives its pin low to run.
    /// </summary>
    /// <param name="inverted">True for a fan that runs when its pin is low.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FanFollowsItsThermometerWithHysteresis(bool inverted)
    {
        SetUpFan(inverted);
        Run(0.3);
        Assert.False(FanRuns(inverted));

        SetTemperature(50.5);
        Run(0.3);
        Assert.True(FanRuns(inverted));

        SetTemperature(47);
        Run(0.3);
        Assert.True(FanRuns(inverted));

        SetTemperature(44);
        Run(0.3);
        Assert.False(FanRuns(inverted));
    }

    /// <summary>
    /// A thermistor that reads as disconnected runs the fan, so whatever it cools is safe.
    /// </summary>
    [Fact]
    public void DisconnectedThermistorRunsTheFan()
    {
        SetUpFan();
        Run(0.3);
        Assert.False(FanRuns());

        // At 0 K the simulated thermistor reads as an open circuit.
        lock (NativeBoard.BoardLock)
            NativeBoard.SetTemperature(handle, THERMISTOR_PIN, 0);
        Run(0.3);
        Assert.True(FanRuns());
    }

    /// <summary>
    /// The fan is controlled whatever the board is doing: after an emergency stop, which turns heaters and motors off,
    /// it still switches with its thermometer.
    /// </summary>
    [Fact]
    public void FanRunsAfterAnEmergencyStop()
    {
        SetUpFan();
        Run(0.3);
        InjectImmediate(Encode(nameof(CommandCode.EMERGENCY_STOP)));

        SetTemperature(80);
        Run(0.3);
        Assert.True(FanRuns());
        SetTemperature(25);
        Run(0.3);
        Assert.False(FanRuns());
    }

    /// <summary>
    /// The board saves its fan once its setup has been left alone for the save delay, and after a power cycle runs it
    /// again by itself, before any host has set it up.
    /// </summary>
    [Fact]
    public void SavedFanRunsFromPowerUpWithoutTheHost()
    {
        SetUpFan();
        Run(1);
        Assert.Equal(0u, Saves());
        Run(5);
        Assert.Equal(1u, Saves());

        PowerCycle();
        Assert.True(HasFan());
        SetTemperature(70);
        Run(0.3);
        Assert.True(FanRuns());
        SetTemperature(25);
        Run(0.3);
        Assert.False(FanRuns());

        // Without a host nothing settles, so the saved fan keeps running and nothing is saved again.
        Run(10);
        Assert.True(HasFan());
        Assert.Equal(1u, Saves());
    }

    /// <summary>
    /// RESET keeps the fan running; a host that sets it up the same way again writes nothing, and one that doesn't set
    /// it up again drops it once the settings settle, which saves the board without fans.
    /// </summary>
    [Fact]
    public void ResetKeepsFansUntilTheHostSetsTheBoardUpAgain()
    {
        SetUpFan();
        Run(6);
        Assert.Equal(1u, Saves());

        InjectImmediate(Encode(nameof(CommandCode.RESET)));
        SetTemperature(70);
        Run(0.3);
        Assert.True(HasFan());
        Assert.True(FanRuns());

        SetUpFan();
        Run(6);
        Assert.True(HasFan());
        Assert.Equal(1u, Saves());

        InjectImmediate(Encode(nameof(CommandCode.RESET)));
        Run(3);
        Assert.True(FanRuns());
        Run(3);
        Assert.False(HasFan());
        Assert.False(FanRuns());
        Assert.Equal(2u, Saves());

        PowerCycle();
        Run(0.3);
        Assert.False(HasFan());
    }

    /// <summary>
    /// A host that changes the fan's temperature saves the new one, and a fan kept over RESET gives its pin up to a
    /// heater the host sets up there.
    /// </summary>
    [Fact]
    public void ChangesAreSavedAndKeptFansGiveWay()
    {
        SetUpFan();
        Run(6);
        Inject(Encode(nameof(CommandCode.CONFIG_TEMPERATURE_FAN), FAN_PIN, THERMISTOR_PIN, false,
            Temperature.FromDegreesCelsius(60), Hysteresis));
        Run(6);
        Assert.Equal(2u, Saves());

        PowerCycle();
        SetTemperature(55);
        Run(0.3);
        Assert.False(FanRuns());

        InjectImmediate(Encode(nameof(CommandCode.RESET)));
        SetUpThermistor();
        Inject(Encode(nameof(CommandCode.CONFIG_HEATER), 0u, FAN_PIN, THERMISTOR_PIN, 0.05, 0.001, 0.2, 1.0,
            Duration.FromMilliseconds(100), Temperature.FromDegreesCelsius(0), Temperature.FromDegreesCelsius(300),
            Temperature.FromDegreesCelsius(280), TemperatureDelta.FromKelvins(5), 120u, Duration.FromSeconds(20),
            TemperatureDelta.FromKelvins(2)));
        Run(0.3);
        Assert.False(HasFan());
        Assert.Equal(0, RunState());
    }

    /// <summary>
    /// A board that never had fans never writes its flash, however often it is set up.
    /// </summary>
    [Fact]
    public void BoardWithoutFansSavesNothing()
    {
        SetUpThermistor();
        Run(6);
        InjectImmediate(Encode(nameof(CommandCode.RESET)));
        Run(6);
        Assert.Equal(0u, Saves());
    }

    /// <summary>
    /// A fan whose thermistor wasn't set up is an invalid message, which faults the board.
    /// </summary>
    [Fact]
    public void FanWithoutAThermistorIsRefused()
    {
        Inject(Encode(nameof(CommandCode.CONFIG_TEMPERATURE_FAN), FAN_PIN, THERMISTOR_PIN, false, OnAbove, Hysteresis));
        Run(0.1);
        Assert.False(HasFan());
        Assert.Equal(3, RunState());
    }

    /// <summary>
    /// Sets the thermistor up (a Semitec 104GT-2 with a 4.7 kΩ pull-up).
    /// </summary>
    private void SetUpThermistor()
    {
        Thermistor thermistor = Thermistor.Semitec104Gt2;
        Inject(Encode(nameof(CommandCode.CONFIG_THERMISTOR), THERMISTOR_PIN, 4700.0, thermistor.A, thermistor.B, thermistor.C));
    }

    /// <summary>
    /// Sets the thermistor and the fan up: on from <see cref="OnAbove"/>, off below it by more than
    /// <see cref="Hysteresis"/>.
    /// </summary>
    /// <param name="inverted">True for a fan that runs when its pin is low.</param>
    private void SetUpFan(bool inverted = false)
    {
        SetUpThermistor();
        Inject(Encode(nameof(CommandCode.CONFIG_TEMPERATURE_FAN), FAN_PIN, THERMISTOR_PIN, inverted, OnAbove, Hysteresis));
    }

    /// <summary>
    /// Checks whether the fan runs.
    /// </summary>
    /// <param name="inverted">True for a fan that runs when its pin is low.</param>
    /// <returns>True if its pin is at the level that runs it.</returns>
    private bool FanRuns(bool inverted = false)
    {
        lock (NativeBoard.BoardLock)
            return (NativeBoard.PinOutput(handle, FAN_PIN, out _) != 0) != inverted;
    }

    /// <summary>
    /// Checks whether the firmware runs a temperature controlled fan on <see cref="FAN_PIN"/>.
    /// </summary>
    /// <returns>True if it does.</returns>
    private bool HasFan()
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.HasTemperatureFan(handle, FAN_PIN) != 0;
    }

    /// <summary>
    /// Reads how many times the board saved its settings.
    /// </summary>
    /// <returns>The count.</returns>
    private uint Saves()
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.SavedSettings(handle, null, 0, out _);
    }

    /// <summary>
    /// Reads the board's run state.
    /// </summary>
    /// <returns>Its <c>RUN_STATE</c> (0 running, 3 faulted).</returns>
    private byte RunState()
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.RunState(handle);
    }

    /// <summary>
    /// Sets the simulated thermistor's temperature.
    /// </summary>
    /// <param name="celsius">The temperature in °C.</param>
    private void SetTemperature(double celsius)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetTemperature(handle, THERMISTOR_PIN, (ulong)Math.Round(Temperature.FromDegreesCelsius(celsius).Kelvins * 1000));
    }

    /// <summary>
    /// Simulates a power cycle: the board starts again from its saved settings, with no host.
    /// </summary>
    private void PowerCycle()
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.Start(handle, 2);
    }

    /// <summary>
    /// Advances the board's clock, polling it every <see cref="POLL_TICKS"/>.
    /// </summary>
    /// <param name="seconds">How long to run it.</param>
    private void Run(double seconds)
    {
        ulong polls = (ulong)Math.Ceiling(seconds * TICKS_PER_SECOND / POLL_TICKS);
        lock (NativeBoard.BoardLock)
            for (ulong poll = 0; poll < polls; poll++)
                NativeBoard.Advance(handle, POLL_TICKS);
    }

    /// <summary>
    /// Acts on an immediate message on the board.
    /// </summary>
    /// <param name="message">The message.</param>
    private void InjectImmediate(byte[] message)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.InjectImmediate(handle, message, (nuint)message.Length);
    }

    /// <summary>
    /// Buffers a queued message on the board, to start right after the previous command, and polls it once so it runs.
    /// </summary>
    /// <param name="message">The message.</param>
    private void Inject(byte[] message)
    {
        ulong reference = 0;
        byte[] command = CommandTiming.AfterPrevious().Prefix(message, ref reference);
        lock (NativeBoard.BoardLock)
        {
            Assert.True(NativeBoard.InjectQueued(handle, command, (nuint)command.Length) != 0);
            NativeBoard.Advance(handle, 0);
        }
    }

    /// <summary>
    /// Encodes a message for the board.
    /// </summary>
    /// <param name="name">The message's name.</param>
    /// <param name="values">Its values.</param>
    /// <returns>Its bytes.</returns>
    private static byte[] Encode(string name, params SchemaValue[] values)
    {
        Result<BoardMessage> message = BoardMessage.Encode(0, name, values);
        Assert.True(message.IsSuccess, message.IsError ? message.Exception!.Message : null);
        return message.Value!.Bytes.ToArray();
    }
}
