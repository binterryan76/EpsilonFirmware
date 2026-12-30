using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.Machines;
using EpsilonCore.Tools;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Shaping;
using EpsilonCore.Planning;
using EpsilonCore.Scripting;
using EpsilonCore.Tests.Scripting;
using EpsilonCore.Tests.Fakes;
using EpsilonCore.Thermal;
using EpsilonCore.Units;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Engine;

/// <summary>
/// Runs the real <see cref="EpsilonEngine"/> (planner and I/O threads) against a <see cref="FakeBoard"/>.
/// Each test gets its own engine, machine and board.
/// </summary>
public sealed class EngineTests : IDisposable
{
    /// <summary>
    /// The heater's GPIO in <see cref="SetUpHotend"/>.
    /// </summary>
    private const byte HEATER_GPIO = 5;

    /// <summary>
    /// The thermistor's GPIO in <see cref="SetUpHotend"/>: an analog input.
    /// </summary>
    private const byte THERMISTOR_GPIO = 26;

    /// <summary>
    /// How long to wait for the engine before failing a test.
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly CollectingLogger logger = new();
    private readonly EpsilonEngine engine;
    private readonly Machine machine;
    private readonly FakeBoard board;
    private readonly CommunicatorDefinition communicator;

    /// <summary>
    /// Creates an engine with one machine connected to one fake board. Nothing is set up on the machine yet.
    /// </summary>
    public EngineTests()
    {
        engine = new EpsilonEngine(logger, new EngineOptions { PlannerWorkerCount = 1, PinIoThread = false });
        machine = new Machine("Test Machine", DisplayUnits.DefaultMetric, logger, MotionSystemPrecisions.New);
        engine.AddMachineQueue(machine);
        board = new FakeBoard { Name = "Fake Board" };
        communicator = TestMachines.FakeCommunicator(board);
        Assert.True(engine.Connect(machine.Id, communicator).IsSuccess);
    }

    /// <summary>
    /// Shuts the engine down and disconnects the board.
    /// </summary>
    public void Dispose()
    {
        engine.Dispose();
        board.Dispose();
    }

    /// <summary>
    /// Commands reach the firmware once each and in order, and the machine keeps running.
    /// </summary>
    [Fact]
    public async Task CommandsRunInOrder()
    {
        await SetUpBoardAndPin();
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(2), Blink(3)]);

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        IReadOnlyList<DecodedMessage> blinks = board.ReceivedQueued;
        Assert.All(blinks, message => Assert.Equal(nameof(CommandCode.BLINK_PIN), message.Definition.Name));
        Assert.Equal<ulong>([1, 2, 3], BlinkCounts());

        Assert.Equal(MachineQueueStatus.Running, engine.GetMachineQueueStatus(machine.Id));
        Assert.False(machine.Faults.Any);
    }

    /// <summary>
    /// Over a wire that drops, corrupts and delays bytes in both directions, the link still delivers every command
    /// once and in order, and nothing faults.
    /// </summary>
    [Fact]
    public async Task LossyWireStillRunsEveryCommandInOrder()
    {
        await SetUpBoardAndPin();
        board.DropProbability = 0.003;
        board.CorruptProbability = 0.003;
        board.Delay = TimeSpan.FromMilliseconds(2);

        engine.EnqueueCommands(machine.Id, [.. Enumerable.Range(1, 60).Select(count => Blink((uint)count))]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal([.. Enumerable.Range(1, 60).Select(count => (ulong)count)], BlinkCounts());
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A blink drives its pin: high then low once per blink, leaving it low.
    /// </summary>
    [Fact]
    public async Task BlinkDrivesItsPin()
    {
        await SetUpBoardAndPin();
        engine.EnqueueCommands(machine.Id, [SlowBlink(3, seconds: 0.6), SlowBlink(2, seconds: 0.4)]);

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal((false, 10u), board.PinOutput(0));
    }

    /// <summary>
    /// A machine can be found by its name, as a script finds the machine another script added.
    /// </summary>
    [Fact]
    public void MachinesAreFoundByName()
    {
        Assert.Same(machine, engine.GetMachine("Test Machine"));
        Assert.Null(engine.GetMachine("No Such Machine"));
    }

    /// <summary>
    /// <see cref="SetPinOutputImmediateCommand"/> switches a live adjustable output device on the board, on and off; an
    /// inverted one's pin goes low for on.
    /// </summary>
    /// <param name="inverted">True for an <see cref="DigitalOutput.Inverted"/> output.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetPinOutputSwitchesThePin(bool inverted)
    {
        BoardIdentity identity = await IdentifyBoard();
        IoDeviceKey led = new(IoDeviceType.Led, 0);
        engine.EnqueueCommands(machine.Id,
        [
            .. TestMachines.AddBoard(identity: identity),
            new AddPinCommand(TestMachines.OutputPin(), LiveAdjustable: true),
            new AddIoDeviceCommand(new DigitalOutput(led, "LED", TestMachines.OutputPin(), inverted)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(led, 1)));
        await WaitUntil(() => board.PinOutput(0).High != inverted, "the pin to switch on");
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(led, 0)));
        await WaitUntil(() => board.PinOutput(0).High == inverted, "the pin to switch off");

        Assert.Equal(inverted, board.PinOutput(0).High);
    }

    /// <summary>
    /// <see cref="SetPinOutputImmediateCommand"/> refuses a device that doesn't exist, an input, and an output whose pin isn't
    /// live adjustable.
    /// </summary>
    [Fact]
    public async Task SetPinOutputRefusesOtherDevices()
    {
        await SetUpBoardAndPin();
        IoDeviceKey input = await AddInput(gpio: 4);
        IoDeviceKey fixedOutput = new(IoDeviceType.Relay, 0);
        engine.EnqueueCommand(machine.Id, new AddIoDeviceCommand(new DigitalOutput(fixedOutput, "Relay", TestMachines.OutputPin())));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.True((await engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(new IoDeviceKey(IoDeviceType.Fan, 3), 1))).IsError);
        Assert.True((await engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(input, 1))).IsError);
        Assert.True((await engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(fixedOutput, 1))).IsError);
    }

    /// <summary>
    /// <see cref="MachineStateMeasured.OutputValues"/> holds the value an output was last set to, by a
    /// <see cref="SetPinOutputImmediateCommand"/> or a resolved <see cref="SetPinOutputQueueableCommand"/>, as the
    /// device's value (1 is on, also for an inverted output), and each raises an <see cref="OutputSetEvent"/>.
    /// </summary>
    /// <param name="inverted">True for an <see cref="DigitalOutput.Inverted"/> output.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutputValuesHoldTheLastValueSet(bool inverted)
    {
        BoardIdentity identity = await IdentifyBoard();
        IoDeviceKey led = new(IoDeviceType.Led, 0);
        List<OutputSetEvent> events = [];
        machine.EventRaised += (e, _) =>
        {
            if (e is OutputSetEvent set)
                lock (events)
                    events.Add(set);
        };
        engine.EnqueueCommands(machine.Id,
        [
            .. TestMachines.AddBoard(identity: identity),
            new AddPinCommand(TestMachines.OutputPin(), LiveAdjustable: true),
            new AddIoDeviceCommand(new DigitalOutput(led, "LED", TestMachines.OutputPin(), inverted)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.False(machine.Measured.OutputValues.ContainsKey(led));

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new SetPinOutputImmediateCommand(led, 1)));
        await WaitUntil(() => machine.Measured.OutputValues.TryGetValue(led, out double value) && value == 1, "the LED to be recorded on");

        engine.EnqueueCommand(machine.Id, new SetPinOutputQueueableCommand(led, 0));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => machine.Measured.OutputValues[led] == 0, "the LED to be recorded off");
        await WaitUntil(() => board.PinOutput(0).High == inverted, "the pin to switch off");

        lock (events)
            Assert.Equal([new OutputSetEvent(led, 1), new OutputSetEvent(led, 0)], events);
    }

    /// <summary>
    /// Moves send their curves to the board, which runs each for its duration (so they stay in flight instead of
    /// resolving at once) and leaves its steppers exactly where the planner put them, in whole microsteps.
    /// </summary>
    [Fact]
    public async Task MovesDriveTheBoardsSteppers()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        MachineStatePredicted start = machine.CurrentState;
        ICommand[] moves = [ScaraMove(30, 20), ScaraMove(-10, 45), ScaraMove(25, -30)];

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        engine.EnqueueCommands(machine.Id, moves);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.True(watch.Elapsed.TotalSeconds >= PlannedSeconds(start, moves), $"Took {watch.Elapsed.TotalSeconds} s");
        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(machine.CurrentState);
        // Every step was made, and the steps add up to the curve.
        long proximal = proximalEnd - proximalStart;
        long distal = distalEnd - distalStart;
        Assert.Equal((proximal, proximal / CurveFitter.SUBSTEPS_PER_MICROSTEP, 0L, true), board.Stepper(0));
        Assert.Equal((distal, distal / CurveFitter.SUBSTEPS_PER_MICROSTEP, 0L, true), board.Stepper(1));
        Assert.Equal(0, board.StepsLost);
        IReadOnlyList<NativeStep> steps = board.Steps;
        foreach ((byte stepPin, long expected) in new[] { (TestMachines.FIRST_DRIVER_PIN, proximal), ((byte)(TestMachines.FIRST_DRIVER_PIN + 2), distal) })
        {
            List<NativeStep> stepperSteps = [.. steps.Where(step => step.StepPin == stepPin)];
            Assert.Equal(expected / CurveFitter.SUBSTEPS_PER_MICROSTEP, stepperSteps.Sum(step => step.DirHigh != 0 ? 1L : -1L));
            Assert.True(stepperSteps.Zip(stepperSteps.Skip(1)).All(pair => pair.First.Tick <= pair.Second.Tick), "Steps go back in time");
        }
        Assert.Contains(nameof(CommandCode.CONFIG_STEPPER), board.ReceivedQueued.Select(message => message.Definition.Name));
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Connecting the same definition again (as an initialization routine does on a rebuild) keeps its communicator, a
    /// different definition (even a custom one with another delegate) can't take its id, a definition that can't make its communicator says why, and
    /// <see cref="EpsilonEngine.ConnectBoardAsync"/> answers with the board's identity.
    /// </summary>
    [Fact]
    public async Task ConnectingKeepsTheCommunicator()
    {
        Result<BoardIdentity> identity = await engine.ConnectBoardAsync(machine.Id, communicator);

        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        Assert.Equal(TestMachines.Identity().BoardName, identity.Value!.BoardName);
        Assert.True(engine.Connect(machine.Id, communicator).IsSuccess);
        Assert.True(engine.Connect(machine.Id, TestMachines.FakeCommunicator(board)).IsError);
        Assert.True(engine.Connect(machine.Id, new SerialPortDefinition(TestMachines.COMMUNICATOR_ID, "Other", "COM9")).IsError);
        Result missing = engine.Connect(machine.Id, new CustomDefinition(7, "Missing", () => new IOException("unplugged")));
        Assert.Contains("unplugged", missing.Exception!.Message);
        Assert.True((await engine.IdentifyBoardAsync(machine.Id, 7)).IsError);
    }

    /// <summary>
    /// Steppers with TMC2209s are set up over the UART: every register reaches its driver exactly once, before the
    /// stepper is configured, and the machine runs on.
    /// </summary>
    [Fact]
    public async Task TmcDriversAreSetUpOverTheUart()
    {
        foreach (byte address in TestMachines.TmcAddresses)
            board.AddTmcDriver(TestMachines.UART_TX_PIN, address);
        await IdentifyBoard();

        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithTmcSetupCommands(ElectricCurrent.FromAmperes(0.8)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        IReadOnlyList<TmcRegisterWrite> expected = new Tmc2209(TestMachines.OutputPin(TestMachines.UART_TX_PIN),
            TestMachines.OutputPin(TestMachines.UART_RX_PIN), 0, ElectricCurrent.FromAmperes(0.8)).Registers(16).Value!;
        foreach (byte address in TestMachines.TmcAddresses)
            foreach (TmcRegisterWrite write in expected)
                Assert.Equal((write.Value, 1u), board.TmcRegister(TestMachines.UART_TX_PIN, address, write.Register));
        List<string> names = ReceivedNames();
        Assert.True(names.IndexOf(nameof(CommandCode.CONFIG_TMC_UART)) < names.IndexOf(nameof(CommandCode.CONFIG_STEPPER)));
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Changing a TMC2209's settings rewrites its registers on the driver: the current register holds the new current
    /// and has been written twice, and the other driver is untouched.
    /// </summary>
    [Fact]
    public async Task TmcDriverSettingsReachTheDriver()
    {
        foreach (byte address in TestMachines.TmcAddresses)
            board.AddTmcDriver(TestMachines.UART_TX_PIN, address);
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithTmcSetupCommands(ElectricCurrent.FromAmperes(0.8)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Tmc2209 settings = machine.CurrentState.Entities.StepperDrivers[0].Tmc! with { RunCurrent = ElectricCurrent.FromAmperes(0.5) };
        engine.EnqueueCommand(machine.Id, new ConfigureStepperDriverCommand(0, settings));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        uint current = settings.Registers(16).Value!.Single(write => write.Register == Tmc2209.IHOLD_IRUN).Value;
        Assert.Equal((current, 2u), board.TmcRegister(TestMachines.UART_TX_PIN, TestMachines.TmcAddresses[0], Tmc2209.IHOLD_IRUN));
        Assert.Equal(1u, board.TmcRegister(TestMachines.UART_TX_PIN, TestMachines.TmcAddresses[1], Tmc2209.IHOLD_IRUN).Item2);
        Assert.Equal(0.5, machine.CurrentState.Entities.StepperDrivers[0].Tmc!.RunCurrent.Amperes, 9);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A driver that doesn't answer (as without motor power) latches <see cref="FaultType.DriverUnreachable"/>, so the
    /// machine doesn't move a motor on the wrong microstepping. The fault says why every attempt failed: the echo of
    /// the first IFCNT read came back, but no reply.
    /// </summary>
    [Fact]
    public async Task AnUnreachableDriverFaults()
    {
        board.AddTmcDriver(TestMachines.UART_TX_PIN, TestMachines.TmcAddresses[0]);
        await IdentifyBoard();

        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithTmcSetupCommands(ElectricCurrent.FromAmperes(0.8)));

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.DriverUnreachable), "the missing driver to latch a fault");
        Assert.Equal(1u, board.TmcRegister(TestMachines.UART_TX_PIN, TestMachines.TmcAddresses[0], Tmc2209.IHOLD_IRUN).Writes);
        string message = machine.Faults.Active[FaultType.DriverUnreachable].Message;
        Assert.Contains("register 0x01 (GSTAT)", message);
        Assert.Contains("attempt 3: reading IFCNT before the write, no complete answer in time (4 of 12 bytes)", message);
    }

    /// <summary>
    /// Shaped steppers run on the board like unshaped ones: the stream doesn't run dry, and both steppers end exactly
    /// where the planner put them.
    /// </summary>
    [Fact]
    public async Task ShapedMovesDriveTheBoardsSteppers()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)));
        engine.EnqueueCommands(machine.Id,
        [
            new SetInputShaperCommand(new ActuatorKey(false, 0), new InputShaper(InputShaperType.MZV, Frequency.FromHertz(40))),
            new SetInputShaperCommand(new ActuatorKey(false, 1), new InputShaper(InputShaperType.EI, Frequency.FromHertz(30))),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        MachineStatePredicted start = machine.CurrentState;

        engine.EnqueueCommands(machine.Id, [ScaraMove(30, 20), ScaraMove(-10, 45), ScaraMove(25, -30)]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalEnd, long distalEnd) = TestMachines.ScaraStepperSubsteps(machine.CurrentState);
        long proximal = proximalEnd - proximalStart;
        long distal = distalEnd - distalStart;
        Assert.Equal((proximal, proximal / CurveFitter.SUBSTEPS_PER_MICROSTEP, 0L, true), board.Stepper(0));
        Assert.Equal((distal, distal / CurveFitter.SUBSTEPS_PER_MICROSTEP, 0L, true), board.Stepper(1));
        Assert.Equal(0, board.StepsLost);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Pausing mid-move stops the steppers (with the stop tail), and the host moves the axes to where the board says
    /// they stopped, still homed. Resuming finishes the move from there, exactly on the target.
    /// </summary>
    [Fact]
    public async Task PausingMidMoveKeepsPositions()
    {
        MachineStatePredicted start = await SetUpScaraWithDrivers();
        engine.EnqueueCommand(machine.Id, ScaraMove(-10, 45));
        await WaitUntil(() => board.Steps.Count > 200, "the move to get going");

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");

        AssertAxesWhereTheSteppersAre(start, between: true);
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ResumeImmediateCommand()));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        AssertOnTarget(-10, 45);
        AssertAxesWhereTheSteppersAre(start, between: false);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Pausing in the middle of many short moves that blend into each other stops the steppers between two commands
    /// that both end moving, where smoothing makes the steppers lag the plan; the host still puts the axes where the
    /// board says they stopped, and resuming finishes on the target.
    /// </summary>
    [Fact]
    public async Task PausingMidStreamKeepsPositions()
    {
        MachineStatePredicted start = await SetUpScaraWithDrivers();
        engine.EnqueueCommands(machine.Id, [.. Enumerable.Range(1, 30).Select(i => (ICommand)ScaraMove(40, 10 + i))]);
        await WaitUntil(() => board.Steps.Count > 300, "the moves to get going");

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");

        AssertAxesWhereTheSteppersAre(start, between: true);
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ResumeImmediateCommand()));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        AssertOnTarget(40, 40);
        AssertAxesWhereTheSteppersAre(start, between: false);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A temperature wait that finishes much sooner than estimated (the thermistor already reads the target, while the
    /// estimate heats from room temperature) doesn't make the moves after it run dry: the moves held for more moves are
    /// solved by when the boards actually run out, not by the planned time, which counts the wait at its estimate.
    /// </summary>
    [Fact]
    public async Task WaitShorterThanItsEstimateDoesntRunDry()
    {
        await SetUpScaraWithDrivers();
        Pin thermistorPin = new($"GPIO{THERMISTOR_GPIO}", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
        engine.EnqueueCommands(machine.Id,
        [
            new AddPinCommand(TestMachines.OutputPin(HEATER_GPIO)),
            new AddPinCommand(thermistorPin),
            new AddHeaterCommand(new Heater("Hotend", TestMachines.OutputPin(HEATER_GPIO), Activated: false, HeaterKind.Hotend)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0, Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => machine.Measured.GetTemp(0) is Temperature temp && Math.Abs(temp.DegreesCelsius - 25) < 0.5,
            "the thermistor's room temperature");

        List<ICommand> commands =
        [
            new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)),
            WaitForTempCommand.AroundTarget(0, Temperature.FromDegreesCelsius(200), TemperatureDelta.FromKelvins(3), Duration.FromSeconds(60)),
        ];
        // More moves than the planner looks ahead over, so the last ones are held for more moves until the machine runs low.
        for (int loop = 0; loop < 7; loop++)
            foreach ((double x, double y) in new[] { (50.0, 10.0), (50.0, 20.0), (40.0, 20.0), (40.0, 10.0) })
                commands.Add(ScaraMove(x, y, 20));
        engine.EnqueueCommands(machine.Id, commands);
        await WaitUntil(() => machine.Measured.HeaterPowers.TryGetValue(0, out double power) && power > 0.99, "the heater on");
        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(200));

        Task<Result> done = engine.WhenAllCommandsComplete(machine.Id);
        Task finished = await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(40)));
        Assert.True(finished == done, $"Timed out.\n{Log()}");
        Result result = await done;
        Assert.True(result.IsSuccess, $"{(result.IsError ? result.Exception.Message : "")}\n{Log()}");
        AssertOnTarget(40, 10);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Changing the speed factor in the middle of many short moves keeps the slices that are frozen (slowing them on
    /// the board's virtual clock) and plans the rest again behind a restore of the clock, carrying the motion on from a
    /// stream boundary: the board runs on without running dry or faulting, and the moves still end exactly on the
    /// target.
    /// </summary>
    [Fact]
    public async Task ChangingTheSpeedFactorMidStreamCarriesOn()
    {
        MachineStatePredicted start = await SetUpScaraWithDrivers();
        engine.EnqueueCommands(machine.Id, [.. Enumerable.Range(1, 60).Select(i => (ICommand)ScaraMove(40, 10 + (i * 0.5), 10))]);
        await WaitUntil(() => board.Steps.Count > 100, "the moves to get going");

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new SetSpeedFactorImmediateCommand(0.5)));
        await Task.Delay(TimeSpan.FromSeconds(0.5));
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new SetSpeedFactorImmediateCommand(1.5)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        // Only a replan restores the virtual clock with a queued command.
        Assert.Contains(nameof(CommandCode.SET_TIME_SCALE), board.ReceivedQueued.Select(message => message.Definition.Name));

        AssertOnTarget(40, 40);
        AssertAxesWhereTheSteppersAre(start, between: false);
        Assert.Equal(0, board.StepsLost);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A board fault mid-move stops the steppers; the host moves the axes to where they stopped, clearing faults waits
    /// for that, and the next move starts from there.
    /// </summary>
    [Fact]
    public async Task FaultMidMoveKeepsPositions()
    {
        MachineStatePredicted start = await SetUpScaraWithDrivers();
        engine.EnqueueCommand(machine.Id, ScaraMove(-10, 45));
        await WaitUntil(() => board.Steps.Count > 200, "the move to get going");

        board.ReportStop(BoardRunState.Faulted);
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ClearFaultsImmediateCommand()));

        AssertAxesWhereTheSteppersAre(start, between: true);
        engine.EnqueueCommand(machine.Id, ScaraMove(-10, 45));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        AssertOnTarget(-10, 45);
        AssertAxesWhereTheSteppersAre(start, between: false);
    }

    /// <summary>
    /// A board lost mid-move keeps running what it holds while the machine faults. When it comes back it is paused and
    /// reports where its steppers stopped, and the axes move there, still homed; once faults are cleared the next move
    /// starts from there.
    /// </summary>
    [Fact]
    public async Task LostBoardThatRanOnKeepsPositions()
    {
        MachineStatePredicted start = await SetUpScaraWithDrivers();
        engine.EnqueueCommands(machine.Id, [ScaraMove(-10, 45), ScaraMove(20, 40)]);
        await WaitUntil(() => board.Steps.Count > 200, "the move to get going");

        board.DropProbability = 1;
        await engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand());
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommunicationFailed), "the board to be lost");
        int stepsWhileLost = board.Steps.Count;
        await WaitUntil(() => board.Steps.Count > stepsWhileLost + 100, "the board to run on alone");

        board.DropProbability = 0;
        await WaitUntil(() => engine.SendImmediate(machine.Id, new ClearFaultsImmediateCommand()).IsSuccess, "faults to be cleared");
        Assert.Contains(logger.Messages, message => message.Contains("may have run some on its own"));
        Assert.DoesNotContain(logger.Messages, message => message.Contains(nameof(FaultType.PositionLost)));
        AssertAxesWhereTheSteppersAre(start, between: true);

        engine.EnqueueCommand(machine.Id, ScaraMove(-10, 45));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        AssertOnTarget(-10, 45);
        AssertAxesWhereTheSteppersAre(start, between: false);
    }

    /// <summary>
    /// Babysteps move the actuator's board stepper by whole microsteps, the change in the rounded total offset, so
    /// rounding never builds up.
    /// </summary>
    [Fact]
    public async Task BabystepsMoveTheBoardsStepper()
    {
        await SetUpScaraWithDrivers();
        double microstepsPerDegree = 200 * 16 / 360.0;

        for (int i = 0; i < 4; i++)
            await ExpectSuccess(engine.SendImmediateAsync(machine.Id, BabystepImmediateCommand.Rotational(0, Angle.FromDegrees(0.3))));

        long expected = (long)Math.Round(1.2 * microstepsPerDegree);
        await WaitUntil(() => board.Stepper(0).Babysteps == expected, $"{expected} babysteps");
        Assert.Equal(0, board.Stepper(0).Microstep);
        Assert.Equal(1.2, machine.LiveAdjustments.ActuatorOffsetsRotational[0].Degrees, 9);
    }

    /// <summary>
    /// <see cref="EpsilonEngine.IsRunningCommands"/> is true while queued moves run (when the desktop's jog buttons
    /// babystep) and false once they have all run.
    /// </summary>
    [Fact]
    public async Task IsRunningCommandsWhileMovesRun()
    {
        await SetUpScaraWithDrivers();
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.False(engine.IsRunningCommands(machine.Id));

        engine.EnqueueCommands(machine.Id, [ScaraMove(-10, 45), ScaraMove(20, 40), ScaraMove(-10, 45)]);
        await WaitUntil(() => board.Steps.Count > 100, "the moves to get going");
        Assert.True(engine.IsRunningCommands(machine.Id));

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => !engine.IsRunningCommands(machine.Id), "the machine to be idle");
    }

    /// <summary>
    /// Disposing the engine leaves the boards paused with their heaters off and motors disabled, not emergency stopped.
    /// </summary>
    [Fact]
    public async Task ShutdownTurnsEverythingOffWithoutAnEmergencyStop()
    {
        await SetUpBoardAndPin();
        engine.Dispose();

        string[] expected = [nameof(CommandCode.PAUSE), nameof(CommandCode.HEATERS_OFF), nameof(CommandCode.MOTORS_DISABLE)];
        await WaitUntil(() => expected.All(name => ReceivedNames().Contains(name)), "the shutdown messages");
        Assert.DoesNotContain(nameof(CommandCode.EMERGENCY_STOP), ReceivedNames());
        Assert.Equal(MachineQueueStatus.Paused, engine.GetMachineQueueStatus(machine.Id));
        Assert.False(machine.Faults.Any);
    }

    /// <summary>
    /// The engine identifies a board as soon as its communicator is added: the real firmware reports what
    /// <see cref="TestMachines.Identity"/> describes, apart from its restart id and unique id.
    /// </summary>
    [Fact]
    public async Task BoardIdentifiesItself()
    {
        Result<BoardIdentity> identity = await engine.IdentifyBoardAsync(machine.Id, TestMachines.COMMUNICATOR_ID);

        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        BoardIdentity expected = TestMachines.Identity() with { RestartId = board.RestartId, UniqueId = identity.Value!.UniqueId };
        Assert.Equal(expected with { Pins = [] }, identity.Value with { Pins = [] });
        Assert.Equal(expected.Pins, identity.Value.Pins);
        Assert.Equal(8, identity.Value.UniqueId.Length);
        Assert.True((await engine.IdentifyBoardAsync(machine.Id, 99)).IsError);
    }

    /// <summary>
    /// Homing is a conditional command: the firmware waits for the endstops, reports which triggered, and the machine
    /// only resolves (homed, endstops activated) once both have.
    /// </summary>
    [Fact]
    public async Task HomingWaitsForTheEndstops()
    {
        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, true);
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithEndstopsSetupCommands());
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommand(machine.Id, new MoveIntoEndstopsCommand([0, 1]) { Timeout = Duration.FromSeconds(5) });
        await WaitUntil(() => board.ReceivedQueued.Any(message => message.Definition.Name == nameof(CommandCode.MOVE_INTO_ENDSTOPS)),
            "the homing command to reach the board");
        await Task.Delay(100);
        Assert.DoesNotContain(machine.CurrentState.Entities.Endstops.Values, endstop => endstop.Activated);

        board.SetPin(TestMachines.ENDSTOP_PIN_PROXIMAL, true);
        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, false);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.All(machine.CurrentState.Entities.Endstops.Values, endstop => Assert.True(endstop.Activated));
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Homing drives each stepper towards its min endstop (negative) until the endstop triggers, which stops that
    /// stepper at once while the other keeps going. The host counts the microsteps homing moved, so a pause afterwards
    /// (whose <c>STEPPER_POSITIONS</c> are compared with those counts) leaves the axes where homing left them.
    /// </summary>
    [Fact]
    public async Task HomingMovesTheSteppersUntilTheirEndstopsTrigger()
    {
        await IdentifyBoard();
        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, true);
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithEndstopsSetupCommands(withDrivers: true));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommand(machine.Id, new MoveIntoEndstopsCommand([0, 1]) { Timeout = Duration.FromSeconds(10) });
        await WaitUntil(() => board.Stepper(0).Microstep < -100 && board.Stepper(1).Microstep < -100, "both steppers to move");

        board.SetPin(TestMachines.ENDSTOP_PIN_PROXIMAL, true);
        await Task.Delay(50);
        long proximalStopped = board.Stepper(0).Microstep;
        long distalMoving = board.Stepper(1).Microstep;
        await Task.Delay(100);
        Assert.Equal(proximalStopped, board.Stepper(0).Microstep);
        Assert.True(board.Stepper(1).Microstep < distalMoving, "The distal stepper stopped with the proximal one");

        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, false);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        long distalStopped = board.Stepper(1).Microstep;
        await Task.Delay(50);
        Assert.Equal(distalStopped, board.Stepper(1).Microstep);
        Assert.All(machine.CurrentState.Entities.Endstops.Values, endstop => Assert.True(endstop.Activated));
        Assert.Equal(0, board.StepsLost);
        Assert.All(board.Steps, step => Assert.Equal(0, step.DirHigh));

        IReadOnlyList<Length?> homed = [.. machine.CurrentState.Entities.AxesLinear.Values.Select(axis => axis.Pos)];
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");
        await Task.Delay(100);
        Assert.Equal(homed, machine.CurrentState.Entities.AxesLinear.Values.Select(axis => axis.Pos));
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// X and Y can move while Z isn't homed yet (as when a probe homes Z, which first needs X and Y over the bed): the
    /// move runs on the board, Z stays unhomed and its stepper never steps, and Z can't be moved until it is homed.
    /// </summary>
    [Fact]
    public async Task UnhomedAxesTheMoveLeavesAloneDontStopIt()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithZSetupCommands(zHomed: false));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommands(machine.Id,
        [
            MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
                .Add(0, Length.FromMillimeters(30)).Add(1, Length.FromMillimeters(20)), Speed.FromMillimetersPerSecond(50)).Value!,
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal(30, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 6);
        Assert.Equal(20, machine.CurrentState.Entities.AxesLinear[1].Pos!.Value.Millimeters, 6);
        Assert.Null(machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.Equal(0, board.Stepper(TestMachines.Z_STEPPER).Microstep);
        Assert.NotEqual(0, board.Stepper(0).Microstep);
        Assert.False(machine.Faults.Any, Log());

        QueuedCommand refused = MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
            .Add(TestMachines.Z_AXIS, Length.FromMillimeters(5)), Speed.FromMillimetersPerSecond(5)).Value!
            .EnqueueCommandSpecific(machine.CurrentState);
        Assert.Equal(ErrorLevel.Error, refused.ErrorLevel);

        // A pause mid-move puts X and Y where the steppers stopped and still leaves Z unhomed.
        engine.EnqueueCommands(machine.Id,
        [
            MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
                .Add(0, Length.FromMillimeters(-30)).Add(1, Length.FromMillimeters(20)), Speed.FromMillimetersPerSecond(10)).Value!,
        ]);
        long before = board.Steps.Count;
        await WaitUntil(() => board.Steps.Count > before + 200, "the move to get going");
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");
        await Task.Delay(100);
        Assert.NotNull(machine.CurrentState.Entities.AxesLinear[0].Pos);
        Assert.Null(machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.False(machine.Faults.IsLatched(FaultType.InternalError), Log());
    }

    /// <summary>
    /// A move to where the machine already is (as a probe pattern starting where the machine stands) is skipped, and
    /// the commands after it still run.
    /// </summary>
    [Fact]
    public async Task MovesToWhereTheMachineIsAreSkipped()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithZSetupCommands());
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        MoveCommand To(double x, double y, double z) => MoveCommand.New(ImmutableDictionary<uint, Length>.Empty
            .Add(0, Length.FromMillimeters(x)).Add(1, Length.FromMillimeters(y)).Add(TestMachines.Z_AXIS, Length.FromMillimeters(z)),
            Speed.FromMillimetersPerSecond(30)).Value!;
        Assert.Equal(ErrorLevel.Unnecessary, To(40, 10, 0).EnqueueCommandSpecific(machine.CurrentState).ErrorLevel);

        engine.EnqueueCommands(machine.Id, [To(40, 10, 0), To(30, 20, 2)]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal(30, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 6);
        Assert.Equal(2, machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters, 6);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Z can be jogged (a relative move) while the SCARA arm's X and Y aren't homed: only the Z stepper steps, X and Y
    /// stay unhomed, and a pause afterwards keeps them unhomed.
    /// </summary>
    [Fact]
    public async Task ZJogsWhileTheArmIsUnhomed()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithZSetupCommands(scaraHomed: false));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommands(machine.Id,
        [
            MoveCommand.New(linearPositions: ImmutableDictionary<uint, Length>.Empty.Add(TestMachines.Z_AXIS, Length.FromMillimeters(2)),
                requestedSpeedLinear: Speed.FromMillimetersPerSecond(20), absoluteMove: false).Value!,
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await Task.Delay(200);
        Assert.Equal(2 * TestMachines.Z_MICROSTEPS_PER_MM, board.Stepper(TestMachines.Z_STEPPER).Microstep);
        // A second jog, as a jog button pressed again, starts from the first.
        engine.EnqueueCommands(machine.Id,
        [
            MoveCommand.New(linearPositions: ImmutableDictionary<uint, Length>.Empty.Add(TestMachines.Z_AXIS, Length.FromMillimeters(1)),
                requestedSpeedLinear: Speed.FromMillimetersPerSecond(20), absoluteMove: false).Value!,
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal(3, machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters, 6);
        Assert.Equal(3 * TestMachines.Z_MICROSTEPS_PER_MM, board.Stepper(TestMachines.Z_STEPPER).Microstep);
        Assert.Equal(0, board.Stepper(0).Microstep);
        Assert.Equal(0, board.Stepper(1).Microstep);
        Assert.Null(machine.CurrentState.Entities.AxesLinear[0].Pos);
        Assert.Null(machine.CurrentState.Entities.AxesLinear[1].Pos);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");
        await Task.Delay(100);
        Assert.Null(machine.CurrentState.Entities.AxesLinear[0].Pos);
        Assert.Equal(3, machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters, 3);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Probing a 2 × 2 grid with the supported ProbeMesh script on the board: the probe reads triggered whenever the Z stepper is 1 mm or
    /// more below Z = 0 (a flat bed there), so every point measures -1 mm, the mesh is loaded and Z's logical
    /// position is measured from the bed. A pause afterwards leaves the axes where they are, so the host counted the
    /// probing moves. Each probe is a barrier after moves, so this also checks that a barrier the encoder placed in
    /// the stream of slices releases planning when it resolves.
    /// </summary>
    [Fact]
    public async Task ProbingAMeshMeasuresTheBed()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithZSetupCommands(Speed.FromMillimetersPerSecond(1)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        using CancellationTokenSource stop = new();
        Thread bed = new(() =>
        {
            long bedMicrostep = -(long)TestMachines.Z_MICROSTEPS_PER_MM;
            while (!stop.IsCancellationRequested)
            {
                board.SetPin(TestMachines.Z_PROBE_PIN, board.Stepper(TestMachines.Z_STEPPER).Microstep <= bedMicrostep);
                Thread.SpinWait(100);
            }
        })
        { IsBackground = true };
        bed.Start();
        try
        {
            // The supported script, compiled by Roslyn, run in its own frame of the call stack.
            engine.ScriptRunner = ScriptHarness.Runner;
            engine.EnqueueCommands(machine.Id,
            [
                new AddScriptCommand(ScriptHarness.Runner.SupportedScripts.Single(script => script.Definition.Name == SupportedScripts.PROBE_MESH)),
                new RunScriptCommand(SupportedScripts.PROBE_MESH, ImmutableDictionary<string, object>.Empty
                    .Add("MinX", Length.FromMillimeters(30)).Add("MaxX", Length.FromMillimeters(40))
                    .Add("MinY", Length.Zero).Add("MaxY", Length.FromMillimeters(10))
                    .Add("CountX", 2).Add("CountY", 2)
                    .Add("Clearance", Length.FromMillimeters(-0.7))),
            ]);
            await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        }
        finally
        {
            stop.Cancel();
            bed.Join();
        }

        EpsilonCore.Motion.Compensation.BedMesh mesh = machine.CurrentState.MotionSystem.CompositeKinematicSystem.BedMesh!;
        Assert.NotNull(mesh);
        // The fake board advances its clock in chunks (tens of milliseconds when the machine is busy), so it reads the
        // probe up to a chunk late; probing at 1 mm/s keeps that within a few hundredths of a millimeter.
        for (int row = 0; row < 2; row++)
            for (int column = 0; column < 2; column++)
                Assert.InRange(mesh.Height(column, row).Millimeters, -1.06, -0.99);
        double z = machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters;
        Length x = machine.CurrentState.Entities.AxesLinear[0].Pos!.Value;
        Length y = machine.CurrentState.Entities.AxesLinear[1].Pos!.Value;
        Assert.Equal(-0.7 - mesh.HeightAt(x, y).Millimeters, z, 6);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");
        await Task.Delay(100);
        Assert.Equal(z, machine.CurrentState.Entities.AxesLinear[TestMachines.Z_AXIS].Pos!.Value.Millimeters, 3);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// An endstop that reads triggered for less than its debounce time (noise) doesn't stop homing; one that stays
    /// triggered stops its stepper once the debounce time has passed.
    /// </summary>
    [Fact]
    public async Task HomingIgnoresEndstopNoise()
    {
        await IdentifyBoard();
        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, false);
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithEndstopsSetupCommands(withDrivers: true, Duration.FromMilliseconds(100)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommand(machine.Id, new MoveIntoEndstopsCommand([0]) { Timeout = Duration.FromSeconds(10) });
        await WaitUntil(() => board.Stepper(0).Microstep < -100, "the stepper to move");

        board.SetPin(TestMachines.ENDSTOP_PIN_PROXIMAL, true);
        await Task.Delay(10);
        board.SetPin(TestMachines.ENDSTOP_PIN_PROXIMAL, false);
        long afterNoise = board.Stepper(0).Microstep;
        await WaitUntil(() => board.Stepper(0).Microstep < afterNoise - 100, "the stepper to keep moving after the noise");
        Assert.DoesNotContain(machine.CurrentState.Entities.Endstops.Values, endstop => endstop.Activated);

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        board.SetPin(TestMachines.ENDSTOP_PIN_PROXIMAL, true);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.True(watch.Elapsed.TotalMilliseconds >= 100, $"Triggered after {watch.Elapsed.TotalMilliseconds} ms");
        long stopped = board.Stepper(0).Microstep;
        await Task.Delay(50);
        Assert.Equal(stopped, board.Stepper(0).Microstep);
        Assert.True(machine.CurrentState.Entities.Endstops[0].Activated);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A homing command whose endstops never trigger times out on the board, which fails the command and stops the
    /// machine.
    /// </summary>
    [Fact]
    public async Task HomingTimesOut()
    {
        board.SetPin(TestMachines.ENDSTOP_PIN_DISTAL, true);
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithEndstopsSetupCommands());
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        engine.EnqueueCommand(machine.Id, new MoveIntoEndstopsCommand([0, 1]) { Timeout = Duration.FromMilliseconds(300) });

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommandFailed), "the homing command to fail");
        Assert.Contains(logger.Messages, message => message.Contains(nameof(CommandOutcomeStatus.TimedOut)));
        Assert.Equal(MachineQueueStatus.Stopped, engine.GetMachineQueueStatus(machine.Id));
    }

    /// <summary>
    /// A board that restarts starts a new link session. The host treats it as a reboot: the machine must be rebuilt,
    /// and without an initialization routine that fails with <see cref="FaultType.InitializationFailed"/>.
    /// </summary>
    [Fact]
    public async Task RestartedBoardNeedsARebuild()
    {
        await SetUpBoardAndPin();

        await WaitForLink();

        board.Restart(2);

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommunicationFailed), "the restart to be noticed");
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.InitializationFailed), "the rebuild to fail");
        Assert.Contains(logger.Messages, message => message.Contains("restarted"));
    }

    /// <summary>
    /// A rebuild with an initialization routine keeps the active tool, which is still mounted: once the routine adds
    /// the tool again, its offset is back in, without a <see cref="SetActiveToolCommand"/>.
    /// </summary>
    [Fact]
    public async Task RebuildKeepsTheActiveTool()
    {
        EpsilonEngine rebuilding = new(logger, new EngineOptions { PlannerWorkerCount = 1, PinIoThread = false });
        Machine toolMachine = new("Tool Machine", DisplayUnits.DefaultMetric, logger, MotionSystemPrecisions.New);
        Tool tool = new(3, "Left");
        int initialized = 0;
        rebuilding.AddMachineQueue(toolMachine, async (engine, machineId) =>
        {
            Result<BoardIdentity> identity = await engine.IdentifyBoardAsync(machineId, TestMachines.COMMUNICATOR_ID);
            if (identity.IsError)
                return identity.Exception;
            engine.EnqueueCommands(machineId,
            [
                .. TestMachines.AddBoard(identity: identity.Value!),
                new AddToolCommand(tool),
            ]);
            Result result = await engine.WhenAllCommandsComplete(machineId);
            Interlocked.Increment(ref initialized);
            return result;
        });
        FakeBoard toolBoard = new() { Name = "Fake Board" };
        try
        {
            Assert.True(rebuilding.Connect(toolMachine.Id, TestMachines.FakeCommunicator(toolBoard)).IsSuccess);
            await RebuildWithTool(rebuilding, toolMachine, toolBoard, tool, () => Volatile.Read(ref initialized) > 0);
        }
        finally
        {
            rebuilding.Dispose();
            toolBoard.Dispose();
        }
    }

    /// <summary>
    /// Adds a board and a tool to a machine, makes the tool active, restarts the board and checks the rebuilt machine
    /// still has the tool active, for <see cref="RebuildKeepsTheActiveTool"/>.
    /// </summary>
    /// <param name="rebuilding">The engine.</param>
    /// <param name="toolMachine">The machine.</param>
    /// <param name="toolBoard">Its board.</param>
    /// <param name="tool">The tool, which the initialization routine adds again.</param>
    /// <param name="initialized">True once the initialization routine has finished.</param>
    /// <returns>A task that completes when the checks have passed.</returns>
    private async Task RebuildWithTool(EpsilonEngine rebuilding, Machine toolMachine, FakeBoard toolBoard, Tool tool, Func<bool> initialized)
    {

        Result<BoardIdentity> identity = await rebuilding.IdentifyBoardAsync(toolMachine.Id, TestMachines.COMMUNICATOR_ID);
        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        rebuilding.EnqueueCommands(toolMachine.Id,
        [
            .. TestMachines.AddBoard(identity: identity.Value!),
            new AddToolCommand(tool),
            new SetActiveToolCommand(new ToolKey(3)),
        ]);
        await ExpectSuccess(rebuilding.WhenAllCommandsComplete(toolMachine.Id));
        await WaitUntil(() => toolBoard.Received.Any(message => message.Message.Definition.Name == nameof(CommandCode.CLOCK_SYNC_REQUEST)),
            "the board to get a clock sync request");
        await Task.Delay(200);

        toolBoard.Restart(2);

        await WaitUntil(initialized, "the machine to be rebuilt");
        await WaitUntil(() => toolMachine.CurrentState.Entities.Tools.ContainsKey(3), "the tool to be added again");
        Assert.Equal(new ToolKey(3), toolMachine.CurrentState.ActiveToolId);
        Assert.Same(toolMachine.CurrentState.Entities.Tools[3], toolMachine.CurrentState.ActiveTool);
        Assert.False(toolMachine.Faults.IsLatched(FaultType.InitializationFailed));
    }

    /// <summary>
    /// A board that hears nothing from the host for <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/> shuts down and
    /// says so in its clock sync responses; when the host hears it again it rebuilds the machine (which fails here,
    /// with no initialization routine).
    /// </summary>
    [Fact]
    public async Task BoardSideHoldShutsTheBoardDown()
    {
        await SetUpBoardAndPin();
        await WaitForLink();

        board.DropProbability = 1;
        await Task.Delay(100);
        board.SkipTime(TimeSpan.FromSeconds(Constants.COMMUNICATION_HOLD_SECONDS + 1));
        board.DropProbability = 0;

        await WaitUntil(() => logger.Messages.Any(message => message.Contains("communication timeout fired")),
            "the host to notice the board shut down");
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.InitializationFailed), "the rebuild to fail");
    }

    /// <summary>
    /// A board that stops answering is found lost by its link (<see cref="Constants.LINK_MAX_RESENDS_WITHOUT_REPLY"/>
    /// resends), which stops the machine.
    /// </summary>
    [Fact]
    public async Task SilentBoardIsLost()
    {
        await SetUpBoardAndPin();
        await WaitForLink();

        board.DropProbability = 1;
        engine.EnqueueCommand(machine.Id, Blink(1));

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommunicationFailed), "the board to be lost");
        Assert.Equal(MachineQueueStatus.Stopped, engine.GetMachineQueueStatus(machine.Id));
    }

    /// <summary>
    /// A board that goes quiet for long enough to be found lost, but comes back before a command it hasn't received is
    /// due, loses nothing: its link sends it what it missed and the machine never stops.
    /// </summary>
    [Fact]
    public async Task BoardBackBeforeTheDeadlineLosesNothing()
    {
        await SetUpBoardAndPin();
        await WaitForLink();
        engine.EnqueueCommand(machine.Id, SlowBlink(1, seconds: 5));
        await WaitForStart();

        board.DropProbability = 1;
        engine.EnqueueCommands(machine.Id, [Blink(2), Blink(3)]);
        await WaitUntil(() => logger.Messages.Any(message => message.Contains("lost communication")), "the board to be lost");
        board.DropProbability = 0;

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.Equal<ulong>([1, 2, 3], BlinkCounts());
        Assert.False(machine.Faults.Any, Log());
        Assert.Contains(logger.Messages, message => message.Contains("answered again"));
    }

    /// <summary>
    /// Commands a board hasn't received <see cref="Constants.RECOVERY_DEADLINE_SECONDS"/> before they are due are
    /// cancelled (<see cref="CommandCode.CANCEL_FROM"/>): the board drops them when they finally arrive, the commands
    /// before them still finish, and once faults are cleared new commands run.
    /// </summary>
    [Fact]
    public async Task LateCommandsAreCancelled()
    {
        await SetUpBoardAndPin();
        await WaitForLink();
        engine.EnqueueCommand(machine.Id, SlowBlink(1, seconds: 1));
        await WaitForStart();

        board.DropProbability = 1;
        engine.EnqueueCommands(machine.Id, [Blink(2), Blink(3)]);
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommunicationFailed), "the late commands to be cancelled");
        Assert.Equal(MachineQueueStatus.Stopped, engine.GetMachineQueueStatus(machine.Id));
        board.DropProbability = 0;

        await WaitUntil(() => engine.SendImmediate(machine.Id, new ClearFaultsImmediateCommand()).IsSuccess, "faults to be cleared");
        engine.EnqueueCommand(machine.Id, Blink(4));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal<ulong>([1, 4], BlinkCounts());
        DecodedMessage cancel = board.Received.First(message => message.Message.Definition.Name == nameof(CommandCode.CANCEL_FROM)).Message;
        Assert.Equal(1ul, cancel["first"].Bits);
        Assert.Equal(3ul, cancel["end"].Bits);
    }

    /// <summary>
    /// An unnecessary command is skipped and the rest still run.
    /// </summary>
    [Fact]
    public async Task UnnecessaryCommandsAreSkipped()
    {
        await SetUpBoardAndPin();
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(0), Blink(2)]);

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal(2, board.ReceivedQueued.Count);
        Assert.False(machine.Faults.Any);
    }

    /// <summary>
    /// An invalid command latches <see cref="FaultType.CommandInvalid"/> and stops planning; the commands before it
    /// still run and the ones after it are discarded. Clearing faults lets new commands run.
    /// </summary>
    [Fact]
    public async Task InvalidCommandStopsPlanning()
    {
        await SetUpBoardAndPin();
        BlinkPinCommand missingPin = new(99, 1, Duration.FromMilliseconds(1), Duration.FromMilliseconds(1));
        engine.EnqueueCommands(machine.Id, [Blink(1), missingPin, Blink(2)]);

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommandInvalid), "the invalid command to latch a fault");
        await WaitUntil(() => board.ReceivedQueued.Count >= 1, "the command before the invalid one to be sent");
        Assert.Single(board.ReceivedQueued);

        // Faults can only be cleared once the command sent before the invalid one has finished.
        await WaitUntil(() => engine.SendImmediate(machine.Id, new ClearFaultsImmediateCommand()).IsSuccess, "faults to be cleared");
        engine.EnqueueCommand(machine.Id, Blink(3));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal<ulong>([1, 3], BlinkCounts());
    }

    /// <summary>
    /// A board that reports a fault stops the machine and latches <see cref="FaultType.BoardFault"/>. Clearing faults
    /// lets new commands run.
    /// </summary>
    [Fact]
    public async Task BoardFaultStopsTheMachine()
    {
        await SetUpBoardAndPin();
        board.AutoComplete = false;
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(2)]);
        await WaitUntil(() => board.BufferedCount >= 2, "both commands to reach the board");

        board.ReportStop(BoardRunState.Faulted);

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.BoardFault), "the board fault to latch");
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");

        board.AutoComplete = true;
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ClearFaultsImmediateCommand()));
        Assert.False(machine.Faults.Any);
        engine.EnqueueCommand(machine.Id, Blink(3));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// A board's <see cref="CommandCode.FAULT_REPORT"/> latches the fault type its code maps to, with what faulted, and
    /// stops the machine; the <see cref="BoardRunState.Faulted"/> status after it adds no <see cref="FaultType.BoardFault"/>.
    /// </summary>
    [Fact]
    public async Task FaultReportLatchesItsFaultType()
    {
        await SetUpBoardAndPin();
        board.AutoComplete = false;
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(2)]);
        await WaitUntil(() => board.BufferedCount >= 2, "both commands to reach the board");

        board.ReportFault("HEATER_RUNAWAY", entity: 2, detail: -1500);

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.HeaterRunaway), "the heater fault to latch");
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");
        await WaitUntil(() => machine.Measured.BoardStatuses.Values.Any(status => status.State == BoardRunState.Faulted),
            "the faulted status");
        Assert.False(machine.Faults.IsLatched(FaultType.BoardFault), Log());
        Assert.Contains(logger.Messages, message => message.Contains("HEATER_RUNAWAY (entity 2, detail -1500)"));

        board.AutoComplete = true;
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ClearFaultsImmediateCommand()));
        engine.EnqueueCommand(machine.Id, Blink(3));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Faults a board reports while the machine is already stopped are latched too, so every reason is shown.
    /// </summary>
    [Fact]
    public async Task FaultsWhileStoppedAreLatchedToo()
    {
        await SetUpBoardAndPin();
        board.ReportFault("THERMISTOR_OPEN", entity: 26);
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");

        board.ReportFault("MOTOR_OVERCURRENT", entity: 1);

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.MotorOvercurrent), "the second fault to latch");
        Assert.True(machine.Faults.IsLatched(FaultType.ThermistorOpen));
    }

    /// <summary>
    /// A watched input reports its level when watching starts and then each debounced change, as
    /// <see cref="DigitalInputChangedEvent"/>s and in <see cref="MachineStateMeasured.DigitalInputs"/>; a glitch shorter
    /// than the debounce time isn't reported, and stopping the watch stops the reports.
    /// </summary>
    [Fact]
    public async Task WatchedPinReportsDebouncedChanges()
    {
        await SetUpBoardAndPin();
        IoDeviceKey input = await AddInput(gpio: 4);
        ConcurrentQueue<DigitalInputChangedEvent> changes = new();
        machine.EventRaised += (machineEvent, _) =>
        {
            if (machineEvent is DigitalInputChangedEvent change)
                changes.Enqueue(change);
        };

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(input, Duration.FromMilliseconds(50))));
        await WaitUntil(() => changes.Count == 1, "the starting level");
        Assert.False(changes.Single().High);

        board.SetPin(4, true);
        await WaitUntil(() => changes.Count == 2, "the rising edge");
        Assert.True(changes.Last().High);
        Assert.Equal(input, changes.Last().Input);
        Assert.True(machine.Measured.DigitalInputs[input]);

        // Shorter than the debounce time.
        board.SetPin(4, false);
        await Task.Delay(10);
        board.SetPin(4, true);
        await Task.Delay(200);
        Assert.Equal(2, changes.Count);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(input, Duration.Zero, PinEdges.None)));
        await Task.Delay(100);
        board.SetPin(4, false);
        await Task.Delay(200);
        Assert.Equal(2, changes.Count);
    }

    /// <summary>
    /// The board reports its thermistor's temperature, and holds a heater at its target: full power while far below it,
    /// a wait for the temperature finishing once the thermistor reads it, and nothing once the heater is off.
    /// </summary>
    [Fact]
    public async Task HeaterHeatsToItsTarget()
    {
        await SetUpHotend(HeaterVerification.Hotend);
        await WaitUntil(() => machine.Measured.GetTemp(0) is Temperature temp && Math.Abs(temp.DegreesCelsius - 25) < 0.5,
            "the thermistor's room temperature");

        engine.EnqueueCommands(machine.Id,
        [
            new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)),
            WaitForTempCommand.AroundTarget(0, Temperature.FromDegreesCelsius(200), TemperatureDelta.FromKelvins(3), Duration.FromSeconds(30)),
        ]);
        await WaitUntil(() => machine.Measured.HeaterPowers.TryGetValue(0, out double power) && power > 0.99, "the heater at full power");
        Assert.True(board.PinOutput(HEATER_GPIO).Changes > 0);
        Assert.Equal(MachineQueueStatus.Running, engine.GetMachineQueueStatus(machine.Id));

        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(200));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => machine.Measured.GetTemp(0) is Temperature temp && Math.Abs(temp.DegreesCelsius - 200) < 0.5,
            "the thermistor's new temperature");

        engine.EnqueueCommand(machine.Id, new TurnHeaterOffCommand(0));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => machine.Measured.HeaterPowers[0] == 0, "the heater off");
        Assert.False(board.PinOutput(HEATER_GPIO).High);
    }

    /// <summary>
    /// An emergency stop turns the board's heaters off, and the host's state says so too: once faults are cleared, the
    /// same target is set again (not skipped as already set) and the heater heats again.
    /// </summary>
    [Fact]
    public async Task EmergencyStopTurnsHeatersOffInTheState()
    {
        await SetUpHotend(HeaterVerification.Hotend);
        engine.EnqueueCommand(machine.Id, new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => board.PinOutput(HEATER_GPIO).High, "the heater on");

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new EmergencyStopImmediateCommand()));
        await WaitUntil(() => !machine.CurrentState.Entities.Heaters[0].Activated, "the heater off in the state");
        await WaitUntil(() => !board.PinOutput(HEATER_GPIO).High, "the heater off on the board");
        await WaitUntil(() => machine.Measured.BoardStatuses.Values.Any(status => status.State == BoardRunState.EmergencyStopped),
            "the board's emergency stop report");

        await WaitUntil(() => engine.SendImmediate(machine.Id, new ClearFaultsImmediateCommand()).IsSuccess, "faults to be cleared");
        engine.EnqueueCommand(machine.Id, new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.True(machine.CurrentState.Entities.Heaters[0].Activated, Log());
        await WaitUntil(() => board.PinOutput(HEATER_GPIO).High, "the heater on again");
    }

    /// <summary>
    /// A board fault turns its heaters off in the host's state as well as on the board.
    /// </summary>
    [Fact]
    public async Task BoardFaultTurnsHeatersOffInTheState()
    {
        await SetUpHotend(HeaterVerification.Hotend);
        engine.EnqueueCommand(machine.Id, new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(310));
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.HeaterRunaway), "the runaway fault");
        await WaitUntil(() => !machine.CurrentState.Entities.Heaters[0].Activated, "the heater off in the state");
    }

    /// <summary>
    /// A temperature controlled hotend fan is set up on the board, which runs it by its thermometer, saves it once its
    /// setup has settled, and keeps running it after the machine faults.
    /// </summary>
    [Fact]
    public async Task TemperatureControlledFanRunsOnItsBoard()
    {
        const byte fanGpio = 9;
        await SetUpHotend(HeaterVerification.Hotend);
        Pin fanPin = TestMachines.OutputPin(fanGpio);
        engine.EnqueueCommands(machine.Id,
        [
            new AddPinCommand(fanPin),
            new AddIoDeviceCommand(new DigitalOutput(new IoDeviceKey(IoDeviceType.Fan, 0), "Hotend Fan", fanPin)
            {
                TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(50)),
            }),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.True(board.HasTemperatureFan(fanGpio));
        Assert.False(board.PinOutput(fanGpio).High);

        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(60));
        await WaitUntil(() => board.PinOutput(fanGpio).High, "the fan on");

        board.SkipTime(TimeSpan.FromSeconds(6));
        await WaitUntil(() => board.SettingsSaves == 1, "the fan to be saved");

        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(310));
        await WaitUntil(() => machine.Faults.IsLatched(FaultType.HeaterRunaway), "the runaway fault");
        Assert.True(board.PinOutput(fanGpio).High);
    }

    /// <summary>
    /// A thermistor reading above the controller's max temp faults the machine with
    /// <see cref="FaultType.HeaterRunaway"/>, even with the heater off.
    /// </summary>
    [Fact]
    public async Task OverheatingFaultsTheMachine()
    {
        await SetUpHotend(HeaterVerification.Hotend);
        board.SetTemperature(THERMISTOR_GPIO, Temperature.FromDegreesCelsius(310));

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.HeaterRunaway), "the runaway fault");
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");
        Assert.False(board.PinOutput(HEATER_GPIO).High);
    }

    /// <summary>
    /// A heater that doesn't heat faults the machine with <see cref="FaultType.HeaterUnreachable"/> once it has had its
    /// gain time and its error has added up.
    /// </summary>
    [Fact]
    public async Task HeaterThatDoesntHeatFaults()
    {
        await SetUpHotend(new HeaterVerification(TemperatureDelta.FromKelvins(5), 20, Duration.FromSeconds(1), TemperatureDelta.FromKelvins(2)));
        await WaitUntil(() => machine.Measured.GetTemp(0) is not null, "the first reading");

        engine.EnqueueCommand(machine.Id, new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)));

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.HeaterUnreachable), "the unreachable fault");
        Assert.False(machine.Faults.IsLatched(FaultType.HeaterRunaway));
        Assert.False(board.PinOutput(HEATER_GPIO).High);
    }

    /// <summary>
    /// Each resolved change of the active tool raises an <see cref="ActiveToolChangedEvent"/> with the old and new
    /// tool, right after its <see cref="CommandResolvedEvent"/>; making the active tool active again raises none.
    /// </summary>
    [Fact]
    public async Task ActiveToolChangesRaiseEvents()
    {
        await SetUpBoardAndPin();
        ConcurrentQueue<MachineEvent> events = new();
        machine.EventRaised += (machineEvent, _) =>
        {
            if (machineEvent is ActiveToolChangedEvent or CommandResolvedEvent { Command.Command: SetActiveToolCommand })
                events.Enqueue(machineEvent);
        };

        engine.EnqueueCommands(machine.Id,
        [
            new AddToolCommand(new Tool(0, "Left")),
            new AddToolCommand(new Tool(1, "Right")),
            new SetActiveToolCommand(new ToolKey(0)),
            new SetActiveToolCommand(new ToolKey(1)),
            new SetActiveToolCommand(new ToolKey(1)),
            new SetActiveToolCommand(null),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => events.OfType<ActiveToolChangedEvent>().Count() == 3, "the tool changes");

        Assert.Equal([(null, new ToolKey(0)), (new ToolKey(0), new ToolKey(1)), (new ToolKey(1), null)],
            events.OfType<ActiveToolChangedEvent>().Select(change => (change.OldTool, change.NewTool)));
        List<MachineEvent> ordered = [.. events];
        Assert.All(ordered.Select((machineEvent, index) => (machineEvent, index)).Where(pair => pair.machineEvent is ActiveToolChangedEvent),
            pair => Assert.IsType<CommandResolvedEvent>(ordered[pair.index - 1]));
    }

    /// <summary>
    /// Deactivating a board turns its heater off and detaches it (an initialization routine can still connect and
    /// identify it, as when it adds it unplugged on a rebuild); reactivating it while it is still unplugged retries until
    /// it is back, then sets it up again, after which its heater works. Each change raises an
    /// <see cref="EntitiesActivityChangedEvent"/>.
    /// </summary>
    [Fact]
    public async Task DetachedBoardsAreReattached()
    {
        FakeBoard? plugged = board;
        await SetUpDetachable(new CustomDefinition(TestMachines.COMMUNICATOR_ID, "Detachable",
            () => plugged is FakeBoard present ? present : new IOException("unplugged")));
        ConcurrentQueue<EntitiesActivityChangedEvent> changes = new();
        machine.EventRaised += (machineEvent, _) =>
        {
            if (machineEvent is EntitiesActivityChangedEvent change)
                changes.Enqueue(change);
        };
        BoardKey toolBoard = new(0);

        engine.EnqueueCommands(machine.Id,
        [
            new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)),
            new SetEntitiesActiveCommand(ImmutableHashSet.Create<EntityKey>(toolBoard), Active: false),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => changes.Count == 1, "the deactivation event");

        Assert.Contains(nameof(CommandCode.TURN_HEATER_OFF), ReceivedNames());
        Assert.False(machine.CurrentState.Entities.Heaters[0].Activated);
        Assert.True(machine.CurrentState.IsInactive(new HeaterKey(0)));
        Assert.Equal([toolBoard], changes.Single().Deactivated);
        Assert.True(engine.Connect(machine.Id, communicator).IsSuccess);
        Assert.True((await engine.IdentifyBoardAsync(machine.Id, TestMachines.COMMUNICATOR_ID)).IsSuccess);

        // Unplugged: the board loses power, and comes back after the reactivation started looking for it.
        plugged = null;
        board.Restart(restartId: 2);
        int heatersSetUp = ReceivedNames().Count(name => name == nameof(CommandCode.CONFIG_HEATER));
        engine.EnqueueCommands(machine.Id,
        [
            new SetEntitiesActiveCommand(ImmutableHashSet.Create<EntityKey>(toolBoard), Active: true),
            new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(180)),
        ]);
        await Task.Delay(600);
        plugged = board;
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        await WaitUntil(() => changes.Count == 2, "the reactivation event");

        Assert.Equal(heatersSetUp + 1, ReceivedNames().Count(name => name == nameof(CommandCode.CONFIG_HEATER)));
        Assert.Equal([toolBoard], changes.Last().Reactivated);
        Assert.False(machine.CurrentState.IsInactive(new HeaterKey(0)));
        Assert.True(machine.CurrentState.Entities.Heaters[0].Activated);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// Reattaching fails with <see cref="FaultType.ReattachFailed"/>, leaving the board inactive, when a different
    /// board answers (a tool changer that picked up the wrong tool) or when none is found within the timeout.
    /// </summary>
    /// <param name="differentBoard">True for a different board, false for none.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedReattachesFault(bool differentBoard)
    {
        FakeBoard? plugged = board;
        await SetUpDetachable(new CustomDefinition(TestMachines.COMMUNICATOR_ID, "Detachable",
            () => plugged is FakeBoard present ? present : new IOException("unplugged")));
        BoardKey toolBoard = new(0);
        engine.EnqueueCommand(machine.Id, new SetEntitiesActiveCommand(ImmutableHashSet.Create<EntityKey>(toolBoard), Active: false));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        using FakeBoard other = new() { Name = "Other Board" };
        plugged = differentBoard ? other : null;
        engine.EnqueueCommand(machine.Id, new SetEntitiesActiveCommand(ImmutableHashSet.Create<EntityKey>(toolBoard), Active: true,
            ReattachTimeout: Duration.FromSeconds(0.5)));
        await WaitUntil(() => machine.Faults.Active.ContainsKey(FaultType.ReattachFailed), "the reattach to fail");

        string message = machine.Faults.Active[FaultType.ReattachFailed].Message;
        Assert.Contains(differentBoard ? "a different board answered" : "wasn't found within 0.5 s (unplugged)", message);
        Assert.True(machine.CurrentState.IsInactive(toolBoard));
        engine.Dispose();
    }

    /// <summary>
    /// A pin watched for rising edges only reports going high, not going low.
    /// </summary>
    [Fact]
    public async Task WatchedPinReportsOnlyItsEdges()
    {
        await SetUpBoardAndPin();
        IoDeviceKey input = await AddInput(gpio: 4);
        ConcurrentQueue<DigitalInputChangedEvent> changes = new();
        machine.EventRaised += (machineEvent, _) =>
        {
            if (machineEvent is DigitalInputChangedEvent change)
                changes.Enqueue(change);
        };
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(input, Duration.Zero, PinEdges.Rising)));
        await WaitUntil(() => changes.Count == 1, "the starting level");

        board.SetPin(4, true);
        await WaitUntil(() => changes.Count == 2, "the rising edge");
        board.SetPin(4, false);
        await Task.Delay(200);
        board.SetPin(4, true);
        await WaitUntil(() => changes.Count == 3, "the second rising edge");

        Assert.Equal([false, true, true], changes.Select(change => change.High));
    }

    /// <summary>
    /// An inverted input is active while its pin is low, and watching it for rising edges reports it becoming active:
    /// its pin going low.
    /// </summary>
    [Fact]
    public async Task InvertedInputReportsWhenActive()
    {
        await SetUpBoardAndPin();
        IoDeviceKey input = await AddInput(gpio: 4, inverted: true);
        ConcurrentQueue<DigitalInputChangedEvent> changes = new();
        machine.EventRaised += (machineEvent, _) =>
        {
            if (machineEvent is DigitalInputChangedEvent change)
                changes.Enqueue(change);
        };
        board.SetPin(4, true);
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(input, Duration.Zero, PinEdges.Rising)));
        await WaitUntil(() => changes.Count == 1, "the starting level");
        Assert.False(machine.Measured.DigitalInputs[input]);

        board.SetPin(4, false);
        await WaitUntil(() => changes.Count == 2, "the input becoming active");
        board.SetPin(4, true);
        await Task.Delay(200);

        Assert.Equal([false, true], changes.Select(change => change.Active));
        Assert.Equal([true, false], changes.Select(change => change.High));
        Assert.True(machine.Measured.DigitalInputs[input]);
    }

    /// <summary>
    /// Only digital inputs can be watched: not outputs, and not devices that don't exist.
    /// </summary>
    [Fact]
    public async Task OutputsCantBeWatched()
    {
        await SetUpBoardAndPin();
        IoDeviceKey output = new(IoDeviceType.Led, 0);
        engine.EnqueueCommand(machine.Id, new AddIoDeviceCommand(new DigitalOutput(output, "LED", TestMachines.OutputPin())));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.True((await engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(output, Duration.Zero))).IsError);
        Assert.True((await engine.SendImmediateAsync(machine.Id, new WatchPinImmediateCommand(new IoDeviceKey(IoDeviceType.PushButton, 9)))).IsError);
    }

    /// <summary>
    /// Pausing waits for the board to report it paused; resuming lets commands run again.
    /// </summary>
    [Fact]
    public async Task PauseAndResume()
    {
        await SetUpBoardAndPin();

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the machine to pause");
        Assert.Equal(BoardRunState.Paused, board.State);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ResumeImmediateCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Running, "the machine to resume");

        engine.EnqueueCommand(machine.Id, Blink(1));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.Single(board.ReceivedQueued);
    }

    /// <summary>
    /// A command that can't be sent stops the queue before it: nothing after it is sent, and a fault is latched.
    /// </summary>
    [Fact]
    public async Task FailedSendStopsBeforeTheCommand()
    {
        await SetUpBoardAndPin();
        board.FailSends = true;
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(2)]);

        await WaitUntil(() => machine.Faults.Any, "the failed send to latch a fault");
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Stopped, "the machine to stop");
        Assert.Empty(board.ReceivedQueued);
    }

    /// <summary>
    /// Adds the board and one output pin, and waits for them.
    /// </summary>
    /// <returns>A task that completes once the setup commands have resolved.</returns>
    private async Task SetUpBoardAndPin()
    {
        BoardIdentity identity = await IdentifyBoard();
        engine.EnqueueCommands(machine.Id,
        [
            .. TestMachines.AddBoard(identity: identity),
            new AddPinCommand(TestMachines.OutputPin()),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Waits until the engine has identified the board.
    /// </summary>
    /// <returns>The board's identity.</returns>
    private async Task<BoardIdentity> IdentifyBoard()
    {
        Result<BoardIdentity> identity = await engine.IdentifyBoardAsync(machine.Id, TestMachines.COMMUNICATOR_ID);
        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        return identity.Value!;
    }

    /// <summary>
    /// Sets up the SCARA arm with drivers on the board, homed at (40, 10).
    /// </summary>
    /// <returns>The machine once set up.</returns>
    private async Task<MachineStatePredicted> SetUpScaraWithDrivers()
    {
        await IdentifyBoard();
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        return machine.CurrentState;
    }

    /// <summary>
    /// Checks that the machine's axes are homed and where the board's steppers are: their microsteps since
    /// <paramref name="start"/> match the axes' positions to within the rounding of one microstep.
    /// </summary>
    /// <param name="start">The machine when the steppers were set up.</param>
    /// <param name="between">True to also check the axes aren't where they started (the move was cut short).</param>
    private void AssertAxesWhereTheSteppersAre(MachineStatePredicted start, bool between)
    {
        MachineStatePredicted now = machine.CurrentState;
        Assert.All(now.Entities.AxesLinear.Values, axis => Assert.True(axis.IsHomed, $"Axis {axis.Name} isn't homed.\n{Log()}"));
        (long proximalStart, long distalStart) = TestMachines.ScaraStepperSubsteps(start);
        (long proximalNow, long distalNow) = TestMachines.ScaraStepperSubsteps(now);
        Assert.InRange(board.Stepper(0).Microstep - ((proximalNow - proximalStart) / CurveFitter.SUBSTEPS_PER_MICROSTEP), -1, 1);
        Assert.InRange(board.Stepper(1).Microstep - ((distalNow - distalStart) / CurveFitter.SUBSTEPS_PER_MICROSTEP), -1, 1);
        if (between)
            Assert.NotEqual(start.Entities.AxesLinear[0].Pos, now.Entities.AxesLinear[0].Pos);
    }

    /// <summary>
    /// Checks that the SCARA arm's axes are on a target.
    /// </summary>
    /// <param name="x">Target X in mm.</param>
    /// <param name="y">Target Y in mm.</param>
    private void AssertOnTarget(double x, double y)
    {
        Assert.Equal(x, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 6);
        Assert.Equal(y, machine.CurrentState.Entities.AxesLinear[1].Pos!.Value.Millimeters, 6);
    }

    /// <summary>
    /// How long moves take as planned from a machine.
    /// </summary>
    /// <param name="start">The machine before the moves.</param>
    /// <param name="moves">The moves.</param>
    /// <returns>Their planned duration in seconds.</returns>
    private static double PlannedSeconds(MachineStatePredicted start, IEnumerable<ICommand> moves)
    {
        EpsilonCore.Planning.MotionPlanner planner = new(start) { EncodeMoves = false };
        List<QueuedCommand> planned = [];
        foreach (ICommand move in moves)
            planned.AddRange(planner.Plan(move).ReadyToSend);
        planned.AddRange(planner.Flush());
        return planned.Sum(command => command.ExpectedDuration.Seconds);
    }

    /// <summary>
    /// A move of the SCARA arm's X and Y axes.
    /// </summary>
    /// <param name="x">Target X in mm.</param>
    /// <param name="y">Target Y in mm.</param>
    /// <param name="speedMmPerSecond">Requested speed.</param>
    /// <returns>The command.</returns>
    private static MoveCommand ScaraMove(double x, double y, double speedMmPerSecond = 50) =>
        MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(x)).Add(1, Length.FromMillimeters(y)),
            Speed.FromMillimetersPerSecond(speedMmPerSecond)).Value!;

    /// <summary>
    /// Waits until the link is up and the host has heard the board answer clock sync. Setup commands send nothing to
    /// the board, so they can finish before that.
    /// </summary>
    /// <returns>A task that completes once the board has answered.</returns>
    private async Task WaitForLink()
    {
        await WaitUntil(() => board.Received.Any(message => message.Message.Definition.Name == nameof(CommandCode.CLOCK_SYNC_REQUEST)),
            "the board to get a clock sync request");
        await Task.Delay(200);
    }

    /// <summary>
    /// Waits until the board has the first command and has started it, so the host has heard it acknowledged (if not,
    /// the host would rightly cancel it when the wire goes quiet).
    /// </summary>
    /// <returns>A task that completes once the command is running.</returns>
    private async Task WaitForStart()
    {
        await WaitUntil(() => BlinkCounts().Count == 1, "the first command to reach the board");
        await Task.Delay(TimeSpan.FromSeconds(0.4));
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// The blink counts of the blinks the board accepted, in order.
    /// </summary>
    /// <returns>The counts.</returns>
    private List<ulong> BlinkCounts() =>
        [.. board.ReceivedQueued.Where(message => message.Definition.Name == nameof(CommandCode.BLINK_PIN))
            .Select(message => message["blink_count"].Bits)];

    /// <summary>
    /// Creates a short blink of pin 0.
    /// </summary>
    /// <param name="count">Number of blinks, which identifies the command.</param>
    /// <returns>The command.</returns>
    private static BlinkPinCommand Blink(uint count) =>
        new(0, count, Duration.FromMilliseconds(1), Duration.FromMilliseconds(1));

    /// <summary>
    /// Adds a digital input to the machine.
    /// </summary>
    /// <param name="gpio">The board's GPIO number.</param>
    /// <returns>The machine's id for the pin.</returns>
    /// <summary>
    /// Sets up the board with a hotend: a heater on <see cref="HEATER_GPIO"/>, a Semitec 104GT-2 on
    /// <see cref="THERMISTOR_GPIO"/> (at 25 °C) and temperature controller 0 with a max target of 280 °C.
    /// </summary>
    /// <param name="verification">How the board checks the heater.</param>
    /// <returns>A task that completes once the hotend is set up.</returns>
    private async Task SetUpHotend(HeaterVerification verification)
    {
        await SetUpBoardAndPin();
        Pin heaterPin = TestMachines.OutputPin(HEATER_GPIO);
        Pin thermistorPin = new($"GPIO{THERMISTOR_GPIO}", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
        engine.EnqueueCommands(machine.Id,
        [
            new AddPinCommand(heaterPin),
            new AddPinCommand(thermistorPin),
            new AddHeaterCommand(new Heater("Hotend", heaterPin, Activated: false, HeaterKind.Hotend)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0, Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)
            {
                Verification = verification,
            }),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Identifies the board and adds it with a communicator definition that can reattach it, and a hotend (heater,
    /// thermometer and temperature controller 0) on it, and waits for them.
    /// </summary>
    /// <param name="stored">The board's communicator definition, as the machine stores it.</param>
    /// <returns>A task that completes once they are set up.</returns>
    private async Task SetUpDetachable(CommunicatorDefinition stored)
    {
        BoardIdentity identity = await IdentifyBoard();
        Pin heaterPin = TestMachines.OutputPin(HEATER_GPIO);
        Pin thermistorPin = new($"GPIO{THERMISTOR_GPIO}", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
        engine.EnqueueCommands(machine.Id,
        [
            new AddCommunicatorDefinitionCommand(stored),
            new AddBoardCommand(new Board("Tool Board", TestMachines.COMMUNICATOR_ID, identity)),
            new AddPinCommand(heaterPin),
            new AddPinCommand(thermistorPin),
            new AddHeaterCommand(new Heater("Hotend", heaterPin, Activated: false, HeaterKind.Hotend)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0, Temperature.FromDegreesCelsius(280), PidGains.TypicalHotend)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Adds a digital input pin and a general input device on it, and waits for them.
    /// </summary>
    /// <param name="gpio">The pin's GPIO number, which is also the device's id.</param>
    /// <param name="inverted">True if the input is active when its pin reads low.</param>
    /// <returns>The device's key.</returns>
    private async Task<IoDeviceKey> AddInput(byte gpio, bool inverted = false)
    {
        Pin pin = new($"GPIO{gpio}", $"Input {gpio}", boardId: 0, isOutput: false, isDigital: true);
        IoDeviceKey key = new(IoDeviceType.GeneralInput, gpio);
        engine.EnqueueCommands(machine.Id,
        [
            new AddPinCommand(pin),
            new AddIoDeviceCommand(new DigitalInput(key, $"Input {gpio}", pin, inverted)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        return key;
    }

    /// <summary>
    /// The names of the messages the board accepted, in order.
    /// </summary>
    /// <returns>The names.</returns>
    private List<string> ReceivedNames() => [.. board.Received.Select(message => message.Message.Definition.Name)];

    /// <summary>
    /// Creates one long blink of pin 0.
    /// </summary>
    /// <param name="count">Number of blinks, which identifies the command.</param>
    /// <param name="seconds">How long the whole command takes.</param>
    /// <returns>The command.</returns>
    private static BlinkPinCommand SlowBlink(uint count, double seconds) =>
        new(0, count, Duration.FromSeconds(seconds / count / 2), Duration.FromSeconds(seconds / count / 2));

    /// <summary>
    /// Awaits an engine result and fails the test, with the log, if it is an error or takes too long.
    /// </summary>
    /// <param name="task">The engine's task.</param>
    /// <returns>A task that completes once the result is checked.</returns>
    private async Task ExpectSuccess(Task<Result> task)
    {
        Task finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, $"Timed out.\n{Log()}");
        Result result = await task;
        Assert.True(result.IsSuccess, $"{(result.IsError ? result.Exception.Message : "")}\n{Log()}");
    }

    /// <summary>
    /// Polls a condition until it holds, failing the test (with the log) after <see cref="Timeout"/>.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="what">What is being waited for, for the failure message.</param>
    /// <returns>A task that completes once the condition holds.</returns>
    private async Task WaitUntil(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}.\n{Log()}");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Everything logged so far, one message per line.
    /// </summary>
    /// <returns>The log.</returns>
    private string Log() => string.Join("\n", logger.Messages);
}
