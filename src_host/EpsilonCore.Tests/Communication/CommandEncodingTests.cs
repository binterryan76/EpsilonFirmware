using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ProgramCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Probing;
using EpsilonCore.Thermal;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Encodes every command: each one's messages must go to the machine's board, be of the right kind (queued or
/// immediate), decode with the schema to exactly their own bytes and not be too long for their kind. A new command type fails
/// <see cref="EveryCommandTypeIsCovered"/> until it is added here.
/// </summary>
public class CommandEncodingTests
{
    /// <summary>
    /// Command types that never send anything to a board, so they have no messages to check.
    /// </summary>
    private static readonly Type[] SendNothing =
    [
        typeof(AddBoardCommand),
        typeof(AddEndstopCommand),
        typeof(AddExtruderCommand),
        typeof(AddHeaterCommand),
        typeof(AddKinematicsCommand),
        typeof(AddLinearAxisCommand),
        typeof(AddRotationalAxisCommand),
        typeof(AddToolCommand),
        typeof(AddStepperDriverCommand),
        typeof(AddCommunicatorDefinitionCommand),
        typeof(EpsilonCore.Commands.ToolCommands.SetActiveToolCommand),
        typeof(EpsilonCore.Commands.ToolCommands.SetToolOffsetCommand),
        typeof(AddPinCommand),
        typeof(SetFaultPolicyCommand),
        typeof(SetBedMeshCommand),
        typeof(BuildBedMeshCommand),
        typeof(AddZProbeCommand),
        typeof(SetPressureAdvanceCommand),
        typeof(SetInputShaperCommand),
        typeof(AddTriggerCommand),
        typeof(SetTriggerEnabledCommand),
        typeof(RemoveTriggerCommand),
        typeof(AddScriptCommand),
        typeof(RunScriptCommand),
        typeof(SetUnitSetCommand),
        typeof(SetPositioningCommand),
        typeof(SetExtrusionPositioningCommand),
        typeof(SetFeedrateCommand),
        typeof(SetMoveAccelerationCommand),
        typeof(SetSpeedFactorQueueableCommand),
        typeof(WaitForMovesCommand),
        typeof(SetAxisPositionsCommand),
        typeof(ResetProgramOffsetsCommand),
        typeof(SkippedCommand),
        typeof(UnboundCommandFailure),
    ];

    /// <summary>
    /// Command types the planner makes or places in the stream of slices (once their moves are solved); covered by
    /// <see cref="MovesAreSentAsSlicesWhenPlanned"/>.
    /// </summary>
    private static readonly Type[] EncodedWhenPlanned = [typeof(MoveCommand), typeof(TrajectorySlice)];

    /// <summary>
    /// Command types whose messages need a machine of their own; covered by
    /// <see cref="TmcDriverSettingsAreSentAgain"/> and <see cref="ReactivatedBoardsAreSetUpAgain"/>.
    /// </summary>
    private static readonly Type[] EncodedSeparately = [typeof(ConfigureStepperDriverCommand), typeof(SetEntitiesActiveCommand)];

    /// <summary>
    /// The id of the first of two drivers added to <see cref="Machine"/> that no stepper uses.
    /// </summary>
    private const uint SPARE_DRIVER = 3;

    /// <summary>
    /// An analog input added to <see cref="Machine"/> but not read by a thermometer.
    /// </summary>
    private static readonly Pin SpareThermistorPin = new("GPIO27", "Spare Thermistor", boardId: 0, isOutput: false, isDigital: false);

    /// <summary>
    /// A digital output added to <see cref="Machine"/> but not used by any device, for a temperature controlled fan.
    /// </summary>
    private static readonly Pin SpareFanPin = new("GPIO8", "Spare Fan", boardId: 0, isOutput: true, isDigital: true);

    /// <summary>
    /// The live adjustable light's output device in <see cref="Machine"/>.
    /// </summary>
    private static readonly IoDeviceKey Light = new(IoDeviceType.Led, 0);

    /// <summary>
    /// One queued command of every type that sends data, run on <see cref="Machine"/>.
    /// </summary>
    private static readonly ICommand[] QueuedCommands =
    [
        new BlinkPinCommand(PinIds.Blinker, 3, Duration.FromMilliseconds(100), Duration.FromMilliseconds(50)),
        new AddThermometerCommand(new Thermometer("Spare Thermistor", SpareThermistorPin, Thermistor.Generic3950, ElectricResistance.FromOhms(4700))),
        new AddTempControllerCommand(new TempController("Spare", heaterId: 1, thermometerId: 0, Temperature.FromDegreesCelsius(120), PidGains.TypicalHotend)
        {
            Verification = HeaterVerification.Bed,
        }),
        new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(210)),
        new TurnHeaterOffCommand(0),
        new WaitForTempCommand(0, Temperature.FromDegreesCelsius(195), Temperature.FromDegreesCelsius(205), Duration.FromSeconds(90)),
        new MoveIntoEndstopsCommand([0, 1]),
        new ProbeCommand(0),
        new RestoreTimeScaleCommand(),
        new AddActuatorRotationalCommand(TestMachines.Motor("Spare") with { DriverId = SPARE_DRIVER }),
        new AddActuatorLinearCommand(Linear("Spare Z") with { DriverId = SPARE_DRIVER + 1 }),
        new DwellCommand(Duration.FromMilliseconds(250)),
        new SetMotorsEnabledCommand(false),
        new SetMotorsEnabledCommand(true, AxesLinear: [0]),
        new EmergencyStopQueueableCommand(),
        new SetPinOutputQueueableCommand(Light, 0.5),
        new AddIoDeviceCommand(new DigitalOutput(new IoDeviceKey(IoDeviceType.Fan, 0), "Hotend Fan", SpareFanPin, Inverted: true)
        {
            TemperatureControl = new TemperatureControl(0, Temperature.FromDegreesCelsius(50)),
        }),
    ];

    /// <summary>
    /// One queueable command of every type that sends an immediate command once everything before it has run, planned on
    /// <see cref="Machine"/>: each sends nothing when queued, and its immediate command encodes valid messages.
    /// </summary>
    private static readonly IQueuedImmediateCommand[] QueuedImmediateCommands =
    [
        new PauseQueueableCommand(),
        new StatusQueryQueueableCommand(),
        new WatchPinQueueableCommand(new IoDeviceKey(IoDeviceType.Endstop, 1)),
        new BabystepQueueableCommand(BabystepImmediateCommand.Linear(0, Length.FromMillimeters(0.02))),
        new SetTemperatureOffsetQueueableCommand(0, TemperatureDelta.FromKelvins(3)),
    ];

    /// <summary>
    /// One immediate command of every type, sent to <see cref="Machine"/>.
    /// </summary>
    private static readonly IImmediateCommand[] ImmediateCommands =
    [
        new EmergencyStopImmediateCommand(),
        new PauseImmediateCommand(),
        new ResumeImmediateCommand(),
        new ClearFaultsImmediateCommand(),
        new StatusQueryImmediateCommand(),
        new WatchPinImmediateCommand(new IoDeviceKey(IoDeviceType.Endstop, 0), Duration.FromMilliseconds(5)),
        BabystepImmediateCommand.Linear(0, Length.FromMillimeters(0.02)),
        BabystepImmediateCommand.Rotational(1, Angle.FromDegrees(-0.1)),
        new SetSpeedFactorImmediateCommand(0.5),
        new SetTemperatureOffsetImmediateCommand(0, TemperatureDelta.FromKelvins(-2.5)),
        new SetPinOutputImmediateCommand(Light, 0.75),
    ];

    /// <summary>
    /// A machine with everything the commands need: a SCARA arm with endstops, a linear actuator, a heater with a
    /// thermometer and temperature controller (heating), a spare heater and analog input, a live adjustable light and
    /// an output pin to blink.
    /// </summary>
    private static readonly MachineStatePredicted Machine = BuildMachine();

    /// <summary>
    /// Every command type in EpsilonCore either sends nothing or has a case in this class.
    /// </summary>
    [Fact]
    public void EveryCommandTypeIsCovered()
    {
        HashSet<Type> covered =
        [
            .. SendNothing,
            .. EncodedWhenPlanned,
            .. EncodedSeparately,
            .. QueuedCommands.Select(command => command.GetType()),
            .. ImmediateCommands.Select(command => command.GetType()),
            .. QueuedImmediateCommands.Select(command => command.GetType()),
        ];

        IEnumerable<Type> commandTypes = typeof(ICommand).Assembly.GetTypes().Where(type =>
            !type.IsAbstract && !type.IsInterface &&
            (typeof(ICommand).IsAssignableFrom(type) || typeof(IImmediateCommand).IsAssignableFrom(type)));

        Assert.Empty(commandTypes.Where(type => !covered.Contains(type)).Select(type => type.Name));
    }

    /// <summary>
    /// Each queued command encodes one valid queued message for the board, except that adding a stepper also sends the
    /// machine's stop tail to every board with steppers.
    /// </summary>
    [Fact]
    public void QueuedCommandsEncodeTheirMessages()
    {
        foreach (ICommand command in QueuedCommands)
        {
            QueuedCommand queued = command.EnqueueCommandSpecific(Machine);

            Assert.True(queued.ErrorLevel is ErrorLevel.Success or ErrorLevel.Warning, $"{command.Description}: {queued.DisplayMessage}");
            int expected = command is AddActuatorLinearCommand or AddActuatorRotationalCommand ? 2 : 1;
            Assert.True(queued.Messages.Count == expected, $"{command.Description}: {queued.Messages.Count} messages");
            AssertMessagesAreValid(command.Description, queued.Messages, MessageKind.Queued);
        }
    }

    /// <summary>
    /// Each queueable command that acts through an immediate command plans with a marker to the board, and its
    /// immediate command encodes valid immediate messages for the machine.
    /// </summary>
    [Fact]
    public void QueuedImmediateCommandsSendTheirImmediateCommandWhenReached()
    {
        ImmediateCommandContext context = new(Machine, [TestMachines.COMMUNICATOR_ID]);
        foreach (IQueuedImmediateCommand command in QueuedImmediateCommands)
        {
            QueuedCommand queued = command.EnqueueCommandSpecific(Machine);
            Assert.True(queued.ErrorLevel == ErrorLevel.Success, $"{command.Description}: {queued.DisplayMessage}");
            Assert.Equal(nameof(CommandCode.MARKER), Assert.Single(queued.Messages).Definition.Name);
            AssertMessagesAreValid(command.Description, queued.Messages, MessageKind.Queued);

            Result<IImmutableList<BoardMessage>> messages = command.Immediate.CreateMessages(context);
            Assert.True(messages.IsSuccess, $"{command.Description}: {(messages.IsError ? messages.Exception!.Message : "")}");
            AssertMessagesAreValid(command.Description, messages.Value!, MessageKind.Immediate);
        }
    }

    /// <summary>
    /// Each immediate command encodes valid immediate messages. Only <see cref="SetSpeedFactorImmediateCommand"/> sends none
    /// itself: the I/O thread creates its messages.
    /// </summary>
    [Fact]
    public void ImmediateCommandsEncodeTheirMessages()
    {
        ImmediateCommandContext context = new(Machine, [TestMachines.COMMUNICATOR_ID]);
        foreach (IImmediateCommand command in ImmediateCommands)
        {
            Result<IImmutableList<BoardMessage>> messages = command.CreateMessages(context);

            Assert.True(messages.IsSuccess, $"{command.Description}: {(messages.IsError ? messages.Exception!.Message : "")}");
            Assert.True(messages.Value!.Count == (command is SetSpeedFactorImmediateCommand ? 0 : 1),
                $"{command.Description}: {messages.Value!.Count} messages");
            AssertMessagesAreValid(command.Description, messages.Value!, MessageKind.Immediate);
        }
    }

    /// <summary>
    /// A planned move sends nothing itself: the slices around it send valid MOVE messages to the board that drives its
    /// steppers. A slice can't be queued.
    /// </summary>
    [Fact]
    public void MovesAreSentAsSlicesWhenPlanned()
    {
        MotionPlanner planner = new(Machine);
        MoveCommand move = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(30)).Add(1, Length.FromMillimeters(20)),
            Speed.FromMillimetersPerSecond(50)).Value!;
        Assert.Equal(PlanStepKind.Planned, planner.Plan(move).Kind);

        IReadOnlyList<QueuedCommand> planned = planner.Flush();
        Assert.Empty(Assert.Single(planned, queued => queued.Command is MoveCommand).Messages);
        List<QueuedCommand> slices = [.. planned.Where(queued => queued.Command is TrajectorySlice)];
        Assert.NotEmpty(slices);
        foreach (QueuedCommand slice in slices)
        {
            Assert.NotEmpty(slice.Messages);
            AssertMessagesAreValid(slice.Command.Description, slice.Messages, MessageKind.Queued);
        }
        Assert.Equal(ErrorLevel.Error, new TrajectorySlice(0, 1).EnqueueCommandSpecific(Machine).ErrorLevel);
    }

    /// <summary>
    /// Adding a stepper with a driver sets it up on its board as the board's next stepper.
    /// </summary>
    [Fact]
    public void SteppersAreSetUpOnTheirBoard()
    {
        QueuedCommand added = QueuedCommands.OfType<AddActuatorLinearCommand>().Single().EnqueueCommandSpecific(Machine);

        IStepper z = (IStepper)added.ResultantMachine!.Entities.ActuatorsLinear.Values.Single(actuator => actuator.Name == "Spare Z");
        ulong corner = (ulong)Math.Round(z.Limits.MaxSquareCornerSpeed * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        ulong acceleration = (ulong)Math.Round(z.Limits.BabystepAcceleration * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        Assert.Equal($"CONFIG_STEPPER(stepper=3, step_pin=19, dir_pin=20, enable_pin=21, invert_dir=true, enable_high=false, " +
            $"instant_stop_speed={corner}, babystep_speed={corner}, babystep_acceleration={acceleration})",
            CommunicationSchema.Describe(added.Messages[0].Bytes.AsSpan()));

        // The longest stop tail of the machine's steppers, to its only board.
        double stopTail = StepperSetup.DrivenSteppers(added.ResultantMachine.Entities).Max(stepper => stepper.Limits.StopTailSeconds);
        Assert.Equal($"CONFIG_STOP_TAIL(duration={Math.Round(stopTail * 1e6) / 1e6} s)",
            CommunicationSchema.Describe(added.Messages[1].Bytes.AsSpan()));
    }

    /// <summary>
    /// A stepper's babystep speed goes to its board apart from its square corner speed, and may not be above its
    /// instant-stop speed.
    /// </summary>
    [Fact]
    public void BabystepSpeedIsSetUpAndCheckedAgainstInstantStops()
    {
        AddActuatorLinearCommand template = QueuedCommands.OfType<AddActuatorLinearCommand>().Single();
        StepperMotorLinear spare = (StepperMotorLinear)template.Actuator;
        StepperMotorLinear fast = spare with
        {
            BabystepSpeed = spare.MaxSquareCornerSpeed * 4,
            InstantStopSpeed = spare.MaxSquareCornerSpeed * 4,
        };

        QueuedCommand added = new AddActuatorLinearCommand(fast).EnqueueCommandSpecific(Machine);
        Assert.Equal(ErrorLevel.Success, added.ErrorLevel);
        IStepper z = (IStepper)added.ResultantMachine!.Entities.ActuatorsLinear.Values.Single(actuator => actuator.Name == "Spare Z");
        ulong babystepSpeed = (ulong)Math.Round(z.Limits.BabystepSpeed * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        Assert.Equal(Math.Round(z.Limits.MaxSquareCornerSpeed * 4 * CurveFitter.SUBSTEPS_PER_MICROSTEP), babystepSpeed, 0);
        Assert.Contains($"babystep_speed={babystepSpeed},", CommunicationSchema.Describe(added.Messages[0].Bytes.AsSpan()));

        QueuedCommand refused = new AddActuatorLinearCommand(fast with { InstantStopSpeed = spare.MaxSquareCornerSpeed * 2 })
            .EnqueueCommandSpecific(Machine);
        Assert.Equal(ErrorLevel.Error, refused.ErrorLevel);
    }

    /// <summary>
    /// A stepper's driver pins must be digital outputs that were added to the machine.
    /// </summary>
    [Fact]
    public void DriverPinsMustBeAddedDigitalOutputs()
    {
        Pin endstop = new("GPIO1", "Endstop X", boardId: 0, isOutput: false, isDigital: true);
        ICommand[] refused =
        [
            new AddStepperDriverCommand(new StepDirDriver(9, "A", DriverPin(25), DriverPin(17))),
            new AddStepperDriverCommand(new StepDirDriver(9, "B", endstop, DriverPin(17))),
            new AddStepperDriverCommand(new StepDirDriver(0, "Taken", DriverPin(17), DriverPin(18))),
            new AddActuatorRotationalCommand(TestMachines.Motor("No Driver") with { DriverId = 9 }),
            new AddActuatorRotationalCommand(TestMachines.Motor("Shared") with { DriverId = 0 }),
        ];

        Assert.All(refused, command => Assert.Equal(ErrorLevel.Error, command.EnqueueCommandSpecific(Machine).ErrorLevel));
    }

    /// <summary>
    /// Changing a TMC2209's settings stores them and, since a stepper uses the driver, sends its UART setup and
    /// register writes again, worked out from the new current; a driver without settings refuses.
    /// </summary>
    [Fact]
    public void TmcDriverSettingsAreSentAgain()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithTmcSetupCommands(ElectricCurrent.FromAmperes(0.8)));
        Tmc2209 settings = machine.Entities.StepperDrivers[0].Tmc! with { RunCurrent = ElectricCurrent.FromAmperes(0.5) };

        QueuedCommand queued = new ConfigureStepperDriverCommand(0, settings).EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, queued.ErrorLevel);
        Assert.Equal(0.5, queued.ResultantMachine!.Entities.StepperDrivers[0].Tmc!.RunCurrent.Amperes, 9);
        Assert.Equal([nameof(CommandCode.CONFIG_TMC_UART), .. Enumerable.Repeat(nameof(CommandCode.TMC_WRITE), 7)],
            queued.Messages.Select(message => message.Definition.Name));
        AssertMessagesAreValid(queued.Command.Description, queued.Messages, MessageKind.Queued);
        Assert.Equal(ErrorLevel.Unnecessary, new ConfigureStepperDriverCommand(0, settings).EnqueueCommandSpecific(queued.ResultantMachine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new ConfigureStepperDriverCommand(0, settings).EnqueueCommandSpecific(TestMachines.ScaraWithDrivers()).ErrorLevel);
    }

    /// <summary>
    /// Deactivating and reactivating the board sends valid queued messages (the heaters off and steppers disabled, then
    /// the board's whole setup).
    /// </summary>
    [Fact]
    public void ReactivatedBoardsAreSetUpAgain()
    {
        MachineStatePredicted machine = Machine;
        QueuedCommand off = new SetEntitiesActiveCommand([new BoardKey(0)], Active: false).EnqueueCommandSpecific(machine);
        QueuedCommand on = new SetEntitiesActiveCommand([new BoardKey(0)], Active: true).EnqueueCommandSpecific(off.ResultantMachine!);

        Assert.Equal(ErrorLevel.Success, off.ErrorLevel);
        Assert.Equal(ErrorLevel.Success, on.ErrorLevel);
        AssertMessagesAreValid(off.Command.Description, off.Messages, MessageKind.Queued);
        AssertMessagesAreValid(on.Command.Description, on.Messages, MessageKind.Queued);
        Assert.NotEmpty(on.Messages);
    }

    /// <summary>
    /// A queued message longer than one frame is accepted (it is split across frames when sent), and the longest
    /// possible one still fits in a queued command.
    /// </summary>
    [Fact]
    public void QueuedMessagesLongerThanOneFrameAreAccepted()
    {
        ICommand command = QueuedCommands[0];
        QueuedCommand queued = QueuedCommand.Success(command, Machine, Machine).WithMessages(
            [BoardMessage.Encode(TestMachines.COMMUNICATOR_ID, nameof(CommandCode.MOVE_INTO_ENDSTOPS), Duration.FromSeconds(60),
                SchemaValue.Group(Enumerable.Range(0, 8).Select(pin => (SchemaValue[])
                [
                    (uint)pin, false, Duration.FromMilliseconds(100), (byte)pin, long.MinValue, ulong.MaxValue,
                ])))]);

        Assert.Equal(ErrorLevel.Success, queued.ErrorLevel);
        Assert.InRange(queued.Messages.Single().Bytes.Length, LinkWindow.MAX_PAYLOAD + 1, CommandTiming.MAX_QUEUED_MESSAGE_LENGTH);
    }

    /// <summary>
    /// The values reach the wire in the schema's units.
    /// </summary>
    [Fact]
    public void MessagesCarryTheCommandsValues()
    {
        QueuedCommand homing = new MoveIntoEndstopsCommand([0, 1]).EnqueueCommandSpecific(Machine);
        Assert.Equal(
            "MOVE_INTO_ENDSTOPS(timeout=60 s, endstops=[" +
            "{endstop_pin=1, inverted=false, debounce=0.001 s, stepper=0, speed=-227556, acceleration=6826667}, " +
            "{endstop_pin=2, inverted=true, debounce=0.001 s, stepper=1, speed=-227556, acceleration=6826667}])",
            CommunicationSchema.Describe(homing.Messages.Single().Bytes.AsSpan()));

        QueuedCommand blink = QueuedCommands.OfType<BlinkPinCommand>().Single().EnqueueCommandSpecific(Machine);
        Assert.Equal("BLINK_PIN(pin=6, blink_count=3, high_time=0.1 s, low_time=0.05 s)",
            CommunicationSchema.Describe(blink.Messages.Single().Bytes.AsSpan()));

        ImmediateCommandContext context = new(Machine, [TestMachines.COMMUNICATOR_ID]);
        BoardMessage offset = new SetTemperatureOffsetImmediateCommand(0, TemperatureDelta.FromKelvins(-2.5)).CreateMessages(context).Value!.Single();
        Assert.Equal("SET_TEMPERATURE_OFFSET(controller_id=0, offset=-2.5 K, max_target=573.15 K)",
            CommunicationSchema.Describe(offset.Bytes.AsSpan()));
    }

    /// <summary>
    /// Checks that each message goes to the machine's board, is of the expected kind, decodes to exactly its own bytes
    /// and isn't too long for its kind.
    /// </summary>
    /// <param name="description">The command, for failure messages.</param>
    /// <param name="messages">The messages.</param>
    /// <param name="kind">The kind every message must be.</param>
    private static void AssertMessagesAreValid(string description, IImmutableList<BoardMessage> messages, MessageKind kind)
    {
        int limit = kind == MessageKind.Queued ? CommandTiming.MAX_QUEUED_MESSAGE_LENGTH : Packing.MAX_MESSAGE_LENGTH;
        foreach (BoardMessage message in messages)
        {
            Assert.Equal(TestMachines.COMMUNICATOR_ID, message.CommunicatorId);
            Assert.True(message.Definition.Kind == kind, $"{description}: {message.Definition.Name} is {message.Definition.Kind}");
            Assert.True(message.Bytes.Length <= limit, $"{description}: {message.Bytes.Length} bytes");

            Result<DecodedMessage> decoded = CommunicationSchema.Decode(message.Bytes.AsSpan());
            Assert.True(decoded.IsSuccess, $"{description}: {(decoded.IsError ? decoded.Exception!.Message : "")}");
            Assert.Equal(message.Bytes.Length, decoded.Value!.Length);
        }
    }

    /// <summary>
    /// Builds <see cref="Machine"/> from setup commands, checking that none of them sends anything apart from the
    /// steppers', the thermometer's and the temperature controller's setup, then sets the controller's target so its
    /// heater is on.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted BuildMachine()
    {
        Pin endstopPinX = new("GPIO1", "Endstop X", boardId: 0, isOutput: false, isDigital: true);
        Pin endstopPinY = new("GPIO2", "Endstop Y", boardId: 0, isOutput: false, isDigital: true);
        Pin heaterPin = new("GPIO3", "Heater", boardId: 0, isOutput: true, isDigital: false);
        Pin spareHeaterPin = new("GPIO4", "Spare Heater", boardId: 0, isOutput: true, isDigital: true);
        Pin thermistorPin = new("GPIO26", "Thermistor", boardId: 0, isOutput: false, isDigital: false);
        Pin lightPin = new("GPIO5", "Light", boardId: 0, isOutput: true, isDigital: false);
        Pin blinkerPin = new("GPIO6", "Blinker", boardId: 0, isOutput: true, isDigital: true);
        Pin probePin = new("GPIO7", "Probe", boardId: 0, isOutput: false, isDigital: true);
        Pin[] driverPins = [.. Enumerable.Range(10, 12).Select(gpio => DriverPin((byte)gpio))];

        AxisLinear x = new("X", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(40));
        AxisLinear y = new("Y", KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(-60), PosMax: Length.FromMillimeters(60), Pos: Length.FromMillimeters(10));

        ICommand[] setup =
        [
            .. TestMachines.AddBoard(),
            new AddPinCommand(endstopPinX),
            new AddPinCommand(endstopPinY),
            new AddPinCommand(heaterPin),
            new AddPinCommand(thermistorPin),
            new AddPinCommand(SpareThermistorPin),
            new AddPinCommand(spareHeaterPin),
            new AddPinCommand(lightPin, LiveAdjustable: true),
            new AddPinCommand(blinkerPin),
            new AddPinCommand(probePin),
            .. driverPins.Select(pin => new AddPinCommand(pin)),
            new AddPinCommand(SpareFanPin),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 0), "X Endstop", endstopPinX)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 1), "Y Endstop", endstopPinY, Inverted: true)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.ZProbe, 0), "Probe", probePin)),
            new AddIoDeviceCommand(new AnalogOutput(Light, "Light", lightPin)),
            new AddEndstopCommand(new Endstop("X Endstop", new IoDeviceKey(IoDeviceType.Endstop, 0), isMinEndstop: true)),
            new AddEndstopCommand(new Endstop("Y Endstop", new IoDeviceKey(IoDeviceType.Endstop, 1), isMinEndstop: true)),
            new AddLinearAxisCommand(x),
            new AddLinearAxisCommand(y),
            new AddStepperDriverCommand(new StepDirDriver(0, "Proximal Driver", driverPins[0], driverPins[1])),
            new AddStepperDriverCommand(new StepDirDriver(1, "Distal Driver", driverPins[2], driverPins[3])),
            new AddStepperDriverCommand(new StepDirDriver(2, "Z Driver", driverPins[4], driverPins[5], driverPins[6])),
            new AddStepperDriverCommand(new StepDirDriver(SPARE_DRIVER, "Spare Driver", DriverPin(17), DriverPin(18))),
            new AddStepperDriverCommand(new StepDirDriver(SPARE_DRIVER + 1, "Spare Z Driver", DriverPin(19), DriverPin(20), DriverPin(21), InvertDirection: true)),
            new AddActuatorRotationalCommand(TestMachines.Motor("Proximal") with { DriverId = 0 }),
            new AddActuatorRotationalCommand(TestMachines.Motor("Distal") with { DriverId = 1 }),
            new AddActuatorLinearCommand(Linear("Z") with { DriverId = 2 }),
            new AddKinematicsCommand(new KinematicsScara2D("SCARA", TestMachines.ArmLength, TestMachines.ArmLength),
                [], [0, 1], [0, 1], [], [EndstopSet.MinOnly(0), EndstopSet.MinOnly(1)]),
            new AddLinearAxisCommand(new AxisLinear("Z", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-10), PosMax: Length.FromMillimeters(100), Pos: Length.Zero)),
            new AddKinematicsCommand(new KinematicsLinear("Z"), [0], [], [2], [], []),
            new AddZProbeCommand(new ZProbe("Probe", new IoDeviceKey(IoDeviceType.ZProbe, 0), 0, 1, 2)),
            new AddHeaterCommand(new Heater("Hotend", heaterPin, Activated: false, HeaterKind.Hotend)),
            new AddHeaterCommand(new Heater("Spare", spareHeaterPin, Activated: false, HeaterKind.Bed)),
            new AddThermometerCommand(new Thermometer("Hotend Thermistor", thermistorPin, Thermistor.Semitec104Gt2, ElectricResistance.FromOhms(4700))),
            new AddTempControllerCommand(new TempController("Hotend", heaterId: 0, thermometerId: 0, Temperature.FromDegreesCelsius(300), PidGains.TypicalHotend)),
            new SetTargetTempCommand(0, Temperature.FromDegreesCelsius(200)),
        ];

        MachineStatePredicted machine = TestMachines.Empty();
        foreach (ICommand command in setup)
        {
            QueuedCommand queued = command.EnqueueCommandSpecific(machine);
            if (queued.ErrorLevel is not (ErrorLevel.Success or ErrorLevel.Warning) || queued.ResultantMachine is null)
                throw new InvalidOperationException($"Setup command '{command.Description}' failed: {queued.DisplayMessage}");
            if (queued.Messages.Count != 0 && command is not (AddActuatorLinearCommand or AddActuatorRotationalCommand
                    or AddThermometerCommand or AddTempControllerCommand or SetTargetTempCommand))
                throw new InvalidOperationException($"Setup command '{command.Description}' sends data; move it out of SendNothing.");
            machine = queued.ResultantMachine;
        }

        return machine;
    }

    /// <summary>
    /// A linear stepper without a driver.
    /// </summary>
    /// <param name="name">The motor's name.</param>
    /// <returns>The motor.</returns>
    private static StepperMotorLinear Linear(string name) => new(0, name, 0, 200, 16,
        Speed.FromMillimetersPerSecond(20), Speed.FromMillimetersPerSecond(5), Speed.FromMillimetersPerSecond(10),
        Acceleration.FromMillimetersPerSecondSquared(500), Length.FromMillimeters(8));

    /// <summary>
    /// A digital output on board 0 for a stepper driver.
    /// </summary>
    /// <param name="gpio">Its GPIO number.</param>
    /// <returns>The pin.</returns>
    private static Pin DriverPin(byte gpio) => new($"GPIO{gpio}", $"Driver {gpio}", boardId: 0, isOutput: true, isDigital: true);

    /// <summary>
    /// Ids of the pins added by <see cref="BuildMachine"/>, in the order they are added.
    /// </summary>
    private static class PinIds
    {
        /// <summary>The output pin to blink.</summary>
        public const uint Blinker = 7;
    }
}
