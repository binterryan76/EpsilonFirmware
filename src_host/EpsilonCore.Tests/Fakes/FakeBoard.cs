using EpsilonCore.Communication;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Diagnostics;
using UnitsNet;

namespace EpsilonCore.Tests.Fakes;

/// <summary>
/// A message the simulated board accepted, decoded.
/// </summary>
/// <param name="Message">The message (a queued command without its timing).</param>
/// <param name="Queued">True for a queued command, false for an immediate one.</param>
public sealed record ReceivedMessage(DecodedMessage Message, bool Queued);

/// <summary>
/// A simulated board behind an <see cref="ICommunicator"/>: the real firmware core (<c>src_mcu</c>, through the desktop
/// DLL and <see cref="NativeBoard"/>), so the engine talks to the same link, command buffer and replies as on hardware.
/// A driver thread advances the board's clock in real time at <see cref="CLOCK_HZ"/> (matching
/// <see cref="TestMachines.Board"/>), passes bytes both ways and raises <see cref="BytesReceived"/>, like a serial
/// port's receive thread.
/// <para>
/// Faults can be injected on the wire in both directions: <see cref="DropProbability"/>,
/// <see cref="CorruptProbability"/> and <see cref="Delay"/>.
/// Queued commands run as soon as they are due unless <see cref="AutoComplete"/> is off; then they wait in the board's
/// buffer until <see cref="CompleteNext"/>.
/// </para>
/// </summary>
public sealed class FakeBoard : ICommunicator, IDisposable
{
    /// <summary>
    /// The board's clock frequency, matching <see cref="TestMachines.Board"/>.
    /// </summary>
    public const uint CLOCK_HZ = 180_000_000;

    private readonly int handle;
    private readonly Thread driver;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<(long DueAt, byte[] Bytes)> toBoard = new();
    private readonly Queue<(long DueAt, byte[] Bytes)> toHost = new();
    private readonly ConcurrentQueue<ReceivedMessage> received = new();
    private readonly ConcurrentQueue<NativeStep> steps = new();
    private long stepsLost;
    private readonly Lock faultLock = new();
    private readonly Random random;
    private ulong ticksAdvanced;
    private volatile bool running = true;
    private bool disposed;

    /// <summary>
    /// Creates and powers up a board (it reports <see cref="TestMachines.Identity"/>). Set <see cref="ICommunicator.Name"/>
    /// in the initializer, and connect it with <see cref="TestMachines.FakeCommunicator"/>.
    /// </summary>
    /// <param name="restartId">The board's first restart id.</param>
    /// <param name="seed">Seed for the injected faults, so a failing test can be repeated.</param>
    /// <exception cref="InvalidOperationException">The DLL already simulates <see cref="NativeBoard.MAX_BOARDS"/> boards.</exception>
    public FakeBoard(uint restartId = 1, int seed = 1)
    {
        random = new Random(seed);
        lock (NativeBoard.BoardLock)
        {
            handle = NativeBoard.Create(CLOCK_HZ);
            if (handle < 0)
                throw new InvalidOperationException($"The desktop DLL already simulates {NativeBoard.MAX_BOARDS} boards.");
            NativeBoard.Start(handle, restartId);
        }

        driver = new Thread(Drive) { IsBackground = true, Name = "FakeBoard driver" };
        driver.Start();
    }

    /// <summary>
    /// Raised on the driver thread with the bytes the board sent.
    /// </summary>
    public override event EventHandler<byte[]>? BytesReceived;

    /// <summary>
    /// Whether queued commands run as soon as they are due. Defaults to true. When false they wait in the board's
    /// buffer until <see cref="CompleteNext"/>.
    /// </summary>
    public bool AutoComplete
    {
        get;
        set
        {
            field = value;
            lock (NativeBoard.BoardLock)
                NativeBoard.HoldCommands(handle, value ? (byte)0 : (byte)1);
        }
    } = true;

    /// <summary>
    /// Whether <see cref="Send"/> fails (as if the port were unplugged). Defaults to false.
    /// </summary>
    public bool FailSends { get; set; }

    /// <summary>
    /// The chance that each byte on the wire is lost, in each direction. Defaults to 0.
    /// </summary>
    public double DropProbability { get; set; }

    /// <summary>
    /// The chance that each byte on the wire has a bit flipped, in each direction. Defaults to 0.
    /// </summary>
    public double CorruptProbability { get; set; }

    /// <summary>
    /// How long bytes take to cross the wire, in each direction. Defaults to none.
    /// </summary>
    public TimeSpan Delay { get; set; }

    /// <summary>
    /// The restart id the board reports, which changes when it restarts (see <see cref="Restart"/>).
    /// </summary>
    public uint RestartId
    {
        get
        {
            lock (NativeBoard.BoardLock)
                return NativeBoard.RestartId(handle);
        }
    }

    /// <summary>
    /// The board's run state.
    /// </summary>
    public BoardRunState State
    {
        get
        {
            lock (NativeBoard.BoardLock)
                return (BoardRunState)NativeBoard.RunState(handle);
        }
    }

    /// <summary>
    /// The number of queued commands in the board's buffer that haven't started.
    /// </summary>
    public int BufferedCount
    {
        get
        {
            lock (NativeBoard.BoardLock)
                return (int)NativeBoard.BufferedCount(handle);
        }
    }

    /// <summary>
    /// Every message the board accepted, in order.
    /// </summary>
    public IReadOnlyList<ReceivedMessage> Received => [.. received];

    /// <summary>
    /// The queued commands the board accepted, in order, without their timing.
    /// </summary>
    public IReadOnlyList<DecodedMessage> ReceivedQueued =>
        [.. received.Where(message => message.Queued).Select(message => message.Message)];

    /// <summary>
    /// The board's clock now, in ticks.
    /// </summary>
    public ulong Ticks
    {
        get
        {
            lock (NativeBoard.BoardLock)
                return NativeBoard.Ticks(handle);
        }
    }

    /// <inheritdoc/>
    public override bool Connect() => !disposed;

    /// <inheritdoc/>
    public override void Disconnect() { }

    /// <summary>
    /// Stops the driver thread and frees the simulated board.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        running = false;
        driver.Join();
        lock (NativeBoard.BoardLock)
            NativeBoard.Destroy(handle);
    }

    /// <summary>
    /// Passes bytes to the board, after <see cref="Delay"/> and with faults injected.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>False if <see cref="FailSends"/> is set or the board was disposed.</returns>
    public override bool Send(ReadOnlySpan<byte> bytes)
    {
        if (FailSends || disposed)
            return false;
        toBoard.Enqueue((DueAt(), InjectFaults(bytes.ToArray())));
        return true;
    }

    /// <summary>
    /// Finishes the oldest buffered command at once, as if it had run.
    /// </summary>
    /// <returns>True if a command was finished.</returns>
    public bool CompleteNext()
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.CompleteNext(handle) != 0;
    }

    /// <summary>
    /// Stops the board as if something on it had (a fault or a hardware emergency stop button): it discards its
    /// buffer and reports the state.
    /// </summary>
    /// <param name="state">The state to report.</param>
    public void ReportStop(BoardRunState state)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.ReportStop(handle, (byte)state);
    }

    /// <summary>
    /// Faults the board as if it had detected a problem: it turns everything off, discards its buffer, sends
    /// <see cref="CommandCode.FAULT_REPORT"/> and then reports <see cref="BoardRunState.Faulted"/>.
    /// </summary>
    /// <param name="code">The code's name in the <c>FAULT</c> enum of <c>protocol.def</c>, such as <c>HEATER_RUNAWAY</c>.</param>
    /// <param name="entity">What faulted.</param>
    /// <param name="detail">A code-specific number, 0 if none.</param>
    public void ReportFault(string code, uint entity, long detail = 0)
    {
        byte number = CommunicationSchema.Definition.Value!.Enums["FAULT"].Values[code];
        lock (NativeBoard.BoardLock)
            NativeBoard.ReportFault(handle, number, entity, detail);
    }

    /// <summary>
    /// Simulates a power cycle: the board forgets its session, buffer and configuration and gets a new restart id.
    /// Bytes on the wire are lost.
    /// </summary>
    /// <param name="restartId">The new restart id.</param>
    public void Restart(uint restartId)
    {
        lock (NativeBoard.BoardLock)
        {
            toBoard.Clear();
            toHost.Clear();
            NativeBoard.Start(handle, restartId);
            ticksAdvanced = 0;
            clock.Restart();
        }
    }

    /// <summary>
    /// Jumps the board's clock forward, as if that much time had passed with nothing arriving from the host, and polls
    /// the board once. Its clock then runs on in real time from there.
    /// </summary>
    /// <param name="time">How far to jump.</param>
    public void SkipTime(TimeSpan time)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.Advance(handle, (ulong)(time.TotalSeconds * CLOCK_HZ));
    }

    /// <summary>
    /// Sets a simulated digital input, such as an endstop.
    /// </summary>
    /// <param name="pin">The board's pin id.</param>
    /// <param name="high">True for high.</param>
    public void SetPin(byte pin, bool high)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetPin(handle, pin, high ? (byte)1 : (byte)0);
    }

    /// <summary>
    /// Reads an output the firmware drives, such as the pin a blink toggles.
    /// </summary>
    /// <param name="pin">The board's pin id.</param>
    /// <returns>Whether the pin is driven high, and how many times it changed level.</returns>
    public (bool High, uint Changes) PinOutput(byte pin)
    {
        lock (NativeBoard.BoardLock)
        {
            bool high = NativeBoard.PinOutput(handle, pin, out uint changes) != 0;
            return (high, changes);
        }
    }

    /// <summary>
    /// How many times the firmware saved its settings (its temperature controlled fans and their thermistors) to its
    /// simulated flash since the board was created.
    /// </summary>
    public uint SettingsSaves
    {
        get
        {
            lock (NativeBoard.BoardLock)
                return NativeBoard.SavedSettings(handle, null, 0, out _);
        }
    }

    /// <summary>
    /// Checks whether the firmware runs a temperature controlled fan on a pin.
    /// </summary>
    /// <param name="pin">The board's pin id.</param>
    /// <returns>True if it does, set up by the host or from its saved settings.</returns>
    public bool HasTemperatureFan(byte pin)
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.HasTemperatureFan(handle, pin) != 0;
    }

    /// <summary>
    /// Reads one of the board's steppers.
    /// </summary>
    /// <param name="stepper">The board's stepper (<see cref="Actuator.IStepper.BoardStepper"/>).</param>
    /// <returns>Where its curve has got to in substeps and the steps its curves made (both since it was set up), the
    /// babystep microsteps it made, and whether its driver is set up and enabled.</returns>
    public (long Position, long Microstep, long Babysteps, bool Enabled) Stepper(byte stepper)
    {
        lock (NativeBoard.BoardLock)
        {
            long position = NativeBoard.StepperPosition(handle, stepper, out byte enabled, out long microstep, out long babysteps);
            return (position, microstep, babysteps, enabled != 0);
        }
    }

    /// <summary>
    /// Every step the board has made, in order (per stepper, by tick).
    /// </summary>
    public IReadOnlyList<NativeStep> Steps => [.. steps];

    /// <summary>
    /// Steps the board dropped from its log because the driver thread didn't take them in time; a test should expect 0.
    /// </summary>
    public long StepsLost => Interlocked.Read(ref stepsLost);

    /// <summary>
    /// Sets a simulated thermometer.
    /// </summary>
    /// <param name="pin">The thermometer's pin id.</param>
    /// <param name="temperature">The temperature.</param>
    public void SetTemperature(byte pin, Temperature temperature)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetTemperature(handle, pin, (ulong)Math.Round(temperature.Kelvins * 1000));
    }

    /// <summary>
    /// Puts a simulated TMC2209 on a driver UART's line: it answers on its address and keeps what is written to it. A
    /// UART with no driver on an address gets no answer there, as when a driver has no motor power.
    /// </summary>
    /// <param name="txPin">The UART's send pin.</param>
    /// <param name="address">The driver's address, 0 to 3.</param>
    public void AddTmcDriver(byte txPin, byte address)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.AddTmcDriver(handle, txPin, address);
    }

    /// <summary>
    /// Reads a register of a simulated TMC2209 (<see cref="AddTmcDriver"/>).
    /// </summary>
    /// <param name="txPin">The UART's send pin.</param>
    /// <param name="address">The driver's address, 0 to 3.</param>
    /// <param name="register">The register.</param>
    /// <returns>The last value written to it and how many times it was written (0 if never, or no such driver).</returns>
    public (uint Value, uint Writes) TmcRegister(byte txPin, byte address, byte register)
    {
        lock (NativeBoard.BoardLock)
        {
            uint writes = NativeBoard.TmcRegister(handle, txPin, address, register, out uint value);
            return (value, writes);
        }
    }

    /// <summary>
    /// The driver thread: every millisecond or so, passes due bytes to the board, advances its clock to real time,
    /// collects what it sent and accepted, and raises <see cref="BytesReceived"/> outside the lock.
    /// </summary>
    private void Drive()
    {
        byte[] buffer = new byte[4096];
        byte[] message = new byte[256];
        NativeStep[] stepBuffer = new NativeStep[1024];
        while (running)
        {
            long now = clock.ElapsedTicks;
            List<byte[]> due = [];
            lock (NativeBoard.BoardLock)
            {
                while (toBoard.TryPeek(out (long DueAt, byte[] Bytes) next) && next.DueAt <= now)
                {
                    toBoard.TryDequeue(out _);
                    nuint sent = NativeBoard.SendToBoard(handle, next.Bytes, (nuint)next.Bytes.Length);
                    Debug.Assert(sent == (nuint)next.Bytes.Length, "The board's receive queue overflowed.");
                }

                ulong target = (ulong)(clock.Elapsed.TotalSeconds * CLOCK_HZ);
                NativeBoard.Advance(handle, target > ticksAdvanced ? target - ticksAdvanced : 0);
                ticksAdvanced = Math.Max(target, ticksAdvanced);

                nuint length;
                while ((length = NativeBoard.ReceiveFromBoard(handle, buffer, (nuint)buffer.Length)) > 0)
                    toHost.Enqueue((DueAt(), InjectFaults(buffer[..(int)length])));

                int messageLength;
                while ((messageLength = NativeBoard.TakeReceived(handle, message, (nuint)message.Length, out byte queued)) > 0)
                {
                    Result<DecodedMessage> decoded = CommunicationSchema.Decode(message.AsSpan(0, messageLength));
                    if (decoded.IsSuccess)
                        received.Enqueue(new ReceivedMessage(decoded.Value, queued != 0));
                }

                uint taken;
                while ((taken = NativeBoard.TakeSteps(handle, stepBuffer, (uint)stepBuffer.Length, out uint lost)) > 0 || lost > 0)
                {
                    Interlocked.Add(ref stepsLost, lost);
                    for (int i = 0; i < taken; i++)
                        steps.Enqueue(stepBuffer[i]);
                    if (taken == 0)
                        break;
                }

                while (toHost.TryPeek(out (long DueAt, byte[] Bytes) next) && next.DueAt <= now)
                    due.Add(toHost.Dequeue().Bytes);
            }

            foreach (byte[] bytes in due)
                if (bytes.Length > 0)
                    BytesReceived?.Invoke(this, bytes);

            Thread.Sleep(1);
        }
    }

    /// <summary>
    /// When bytes sent now arrive.
    /// </summary>
    /// <returns>The time, in <see cref="clock"/> ticks.</returns>
    private long DueAt() => clock.ElapsedTicks + (long)(Delay.TotalSeconds * Stopwatch.Frequency);

    /// <summary>
    /// Drops and corrupts bytes at random, as <see cref="DropProbability"/> and <see cref="CorruptProbability"/> say.
    /// </summary>
    /// <param name="bytes">The bytes on the wire.</param>
    /// <returns>The bytes that arrive.</returns>
    private byte[] InjectFaults(byte[] bytes)
    {
        if (DropProbability <= 0 && CorruptProbability <= 0)
            return bytes;

        List<byte> arrived = new(bytes.Length);
        lock (faultLock)
        {
            foreach (byte value in bytes)
            {
                if (random.NextDouble() < DropProbability)
                    continue;
                arrived.Add(random.NextDouble() < CorruptProbability ? (byte)(value ^ (1 << random.Next(8))) : value);
            }
        }
        return [.. arrived];
    }
}
