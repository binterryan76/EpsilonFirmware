using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Engine;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Scripting;
using EpsilonCore.Units;
using EpsilonDesktop.Models;
using EpsilonDesktop.Views;
using EpsilonGCodeInterpreter;
using EpsilonScripting;
using GenericHelpers;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using UnitsNet;

namespace EpsilonDesktop.ViewModels;

public partial class MainViewModel : ObservableObject
{
    /// <summary>
    /// The most lines <see cref="ResponseLog"/> holds; older lines fall off.
    /// </summary>
    private const int MAX_LOG_LINES = 1000;

    /// <summary>
    /// The lines of <see cref="ResponseLog"/>, oldest first, at most <see cref="MAX_LOG_LINES"/>.
    /// </summary>
    private readonly Queue<string> logLines = new();

    /// <summary>
    /// Guards <see cref="logLines"/>: messages are logged from scripts', the engine's and the trigger thread.
    /// </summary>
    private readonly Lock logLock = new();

    [ObservableProperty]
    public partial string ResponseLog { get; set; } = "";

    /// <summary>
    /// Whether the response box scrolls to the bottom whenever a new message is written to <see cref="ResponseLog"/>.
    /// On by default.
    /// </summary>
    [ObservableProperty]
    public partial bool AutoScrollResponses { get; set; } = true;

    /// <summary>
    /// The line of G-code typed in the text box, sent to the selected machine by <see cref="SendCode"/>.
    /// </summary>
    [ObservableProperty]
    public partial string CodeToSend { get; set; } = "";

    public ObservableCollection<string> AxisGraphs { get; set; } = [];

    private readonly EpsilonEngine engine;
    private readonly TextboxResultLogger logger;

    /// <summary>
    /// Runs the startup script and script files, each on a thread of its own, and the
    /// scripts machines call.
    /// </summary>
    private readonly ScriptRunner scriptRunner;



    [ObservableProperty]
    public partial string ScriptFilePath { get; set; } = "";

    public ObservableCollection<MachineViewModel> MachineViewModels { get; set; } = [];

    [ObservableProperty]
    public partial MachineViewModel? SelectedMachineViewModel { get; set; } = null;

    [ObservableProperty]
    public partial AppSettings AppSettings { get; set; }

    /// <summary>
    /// Returns why closing the app now would interrupt a machine (running commands or heating), or null if every
    /// machine is idle.
    /// </summary>
    /// <returns>A description of each busy machine, or null if none is busy.</returns>
    public string? GetShutdownWarning() => engine.GetBusyReason();

    /// <summary>
    /// Shuts every machine down safely and disconnects the boards. Called when the app closes.
    /// </summary>
    public void Shutdown() => engine.Dispose();

    public MainViewModel()
    {
        AppSettings = LoadAppSettings();
        logger = new() { LogFunction = Log };
        engine = new(logger, new EngineOptions { PlannerWorkerCount = AppSettings.PlannerWorkerCount });
        scriptRunner = new(engine, logger, [typeof(MainViewModel).Assembly], ["EpsilonDesktop.Models"]);
        engine.ScriptRunner = scriptRunner;

        AppSettings LoadAppSettings()
        {
            Result<AppSettings> appSettings = AppSettings.Load();

            if (appSettings.IsSuccess)
                return appSettings.Value;
            else
            {
                Log($"Failed to load app settings: {appSettings.Exception.Message}");
                return new();
            }
        }

        // Runs on the thread that added the machine, before the script can queue anything else, so these triggers
        // (and the view models' triggers) are added before any board, setup or motion command. Scripts run on threads
        // of their own, so the tab is made on the UI thread, which the script waits for.
        engine.MachineAdded += (object? sender, Machine machine) =>
            System.Windows.Application.Current.Dispatcher.Invoke(() => AddMachineTab(machine));

        void AddMachineTab(Machine machine)
        {
            AddCommandLogTriggers(engine, machine);

            // Add a new tab for a MachineControl for every machine added.
            Result<MachineViewModel> viewModel = MachineViewModel.New(engine, machine.Id, engine.EngineLogger);
            Debug.Assert(viewModel.IsSuccess);
            MachineViewModels.Add(viewModel.Value);
            if (MachineViewModels.Count == 1)
                SelectedMachineViewModel = viewModel.Value;
        }
    }

    /// <summary>
    /// Adds triggers that log when each of the machine's commands is queued, sent and resolved.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machine">The machine.</param>
    private static void AddCommandLogTriggers(EpsilonEngine engine, Machine machine)
    {
        static void LogCommand(Machine machine, QueuedCommand command, string message) =>
            machine.CurrentState.ResultMessageLogger.Log(
                Helper.GetFormattedDisplayMessage(command.Command, ErrorLevel.Success, message));

        engine.EnqueueCommands(machine.Id,
        [
            new AddTriggerCommand(Trigger.On<CommandQueuedEvent>("Log queued commands", null,
                (e, m) => LogCommand(m, e.Command, "Command queued"))),
            new AddTriggerCommand(Trigger.On<CommandSentEvent>("Log sent commands", null,
                (e, m) => LogCommand(m, e.Command, "Command sent"))),
            new AddTriggerCommand(Trigger.On<CommandResolvedEvent>("Log resolved commands", null,
                (e, m) => LogCommand(m, e.Command, "Command resolved"))),
        ]);
    }

    public async Task OnLoad()
    {
        if (AppSettings.StartupFilePath is null || !File.Exists(AppSettings.StartupFilePath))
            return;

        string startupFileContents;
        try
        {
            startupFileContents = File.ReadAllText(AppSettings.StartupFilePath);
        }
        catch (Exception ex)
        {
            Log($"Couldn't read the startup script: {ex.Message}");
            return;
        }
        await RunScript(startupFileContents, Path.GetFileName(AppSettings.StartupFilePath));
    }

    /// <summary>
    /// Adds a message to <see cref="ResponseLog"/>, dropping the oldest lines beyond <see cref="MAX_LOG_LINES"/>.
    /// Safe from any thread.
    /// </summary>
    /// <param name="message">The message; it may span several lines. Blank messages are ignored.</param>
    /// <returns>Always true.</returns>
    private bool Log(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return true;

        lock (logLock)
        {
            foreach (string line in message.TrimEnd('\r', '\n').Split('\n'))
                logLines.Enqueue(line.TrimEnd('\r'));
            while (logLines.Count > MAX_LOG_LINES)
                logLines.Dequeue();
            ResponseLog = string.Join("\n", logLines) + "\n";
        }
        return true;
    }

    /// <summary>
    /// Copies the whole response log to the clipboard. Logs why if the clipboard is busy.
    /// </summary>
    [RelayCommand]
    public void CopyLog()
    {
        string text;
        lock (logLock)
            text = ResponseLog;
        if (text.Length <= 0)
            return;
        try
        {
            System.Windows.Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Log($"Couldn't copy the log: {ex.Message}");
        }
    }

    /// <summary>
    /// Translates the line of G-code in the text box and enqueues it on the selected machine, logging why it can't.
    /// The box is cleared once the line is sent.
    /// </summary>
    [RelayCommand]
    public void SendCode()
    {
        if (string.IsNullOrWhiteSpace(CodeToSend))
            return;
        if (SelectedMachineViewModel is not MachineViewModel machine)
        {
            Log("Select a machine to send G-code to.");
            return;
        }
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(CodeToSend, CommandSource.Terminal);
        if (commands.IsError)
        {
            Log($"G-code error: {commands.Exception.Message}");
            return;
        }
        engine.EnqueueCommands(machine.MachineId, commands.Value!);
        Log($"> {CodeToSend}");
        CodeToSend = "";
    }

    /// <summary>
    /// Sends the chosen file: a G-code file (.gcode, .gco or .g) is translated and enqueued on the selected machine,
    /// anything else is run as a script.
    /// </summary>
    /// <returns>A task that completes once the file is sent (a script, once it has run).</returns>
    [RelayCommand]
    public async Task SendCodeFile()
    {
        if (Path.GetExtension(ScriptFilePath).ToLowerInvariant() is ".gcode" or ".gco" or ".g")
        {
            SendGCodeFile(ScriptFilePath);
            return;
        }

        string code;
        try
        {
            code = File.ReadAllText(ScriptFilePath);
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            return;
        }
        await RunScript(code, Path.GetFileName(ScriptFilePath));
    }

    /// <summary>
    /// Checks the chosen file without sending it and logs the result: a G-code file (.gcode, .gco or .g) is parsed
    /// and its macros expanded, anything else is compiled as a script.
    /// </summary>
    /// <returns>A task that completes once the file is checked.</returns>
    [RelayCommand]
    public async Task CheckCodeFile()
    {
        string name = Path.GetFileName(ScriptFilePath);
        if (Path.GetExtension(ScriptFilePath).ToLowerInvariant() is ".gcode" or ".gco" or ".g")
        {
            Result<IReadOnlyList<IUnboundCommand>> commands =
                await Task.Run(() => GCodeInterpreter.TranslateFile(ScriptFilePath));
            Log(commands.IsError
                ? $"G-code error in {name}: {commands.Exception.Message}"
                : $"{name} is valid G-code: {commands.Value!.Count} commands.");
            return;
        }

        string code;
        try
        {
            code = File.ReadAllText(ScriptFilePath);
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            return;
        }
        // Compiled as RunScript runs it (no parameters), off the UI thread because Roslyn is slow to start.
        Result<CompiledScript> compiled = await Task.Run(() => scriptRunner.Compile(new ScriptDefinition(name, code, [], name)));
        Log(compiled.IsError
            ? $"Script error in {name}:\n\t{compiled.Exception.Message}"
            : $"{name} compiles.");
    }

    /// <summary>
    /// Translates a G-code file and enqueues it on the selected machine, logging why it can't.
    /// </summary>
    /// <param name="path">The file's path.</param>
    private void SendGCodeFile(string path)
    {
        if (SelectedMachineViewModel is not MachineViewModel machine)
        {
            Log("Select a machine to send G-code to.");
            return;
        }
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.TranslateFile(path);
        if (commands.IsError)
        {
            Log($"G-code error: {commands.Exception.Message}");
            return;
        }
        engine.EnqueueCommands(machine.MachineId, commands.Value!);
        Log($"Sent {commands.Value!.Count} commands from {Path.GetFileName(path)}.");
    }

    /// <summary>
    /// Runs a top-level script on a thread of its own and logs why it failed, if it did.
    /// </summary>
    /// <param name="code">The script's code.</param>
    /// <param name="name">Its file name, or where it came from, for messages.</param>
    private async Task RunScript(string code, string name)
    {
        Result result = await scriptRunner.RunAsync(code, name);
        if (result.IsError)
            Log($"Script error in {name}:\n\t{result.Exception.Message}");
    }

    [RelayCommand]
    public async Task TestCode()
    {
        MotionSystemPrecisions precisions = new(
            Length.FromMillimeters(0.0001),
            Angle.FromDegrees(0.001),
            Duration.FromMicroseconds(10));

        Machine mainMachine = new(
            "Binter Printer",
            DisplayUnits.DefaultMetric,
            logger,
            precisions);

        //MotionSystem motionSystem = MotionSystem.New(mainBoard);
        KinematicsScara2D kinematics = new(
            "Kinematics Scara 2D",
            Length.FromMillimeters(30),
            Length.FromMillimeters(30));

        StepperMotor stepperMotorProximal = new(
            "Proximal Motor",
            boardId: 0,
            fullStepsPerRotation: 200,
            microstepsPerFullStep: 16,
            maxSpeed: RotationalSpeed.FromDegreesPerSecond(360),
            maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(10),
            homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
            maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(3000));

        StepperMotor stepperMotorDistal = new(
            "Distal Motor",
            boardId: 0,
            fullStepsPerRotation: 200,
            microstepsPerFullStep: 16,
            maxSpeed: RotationalSpeed.FromDegreesPerSecond(200),
            maxSquareCornerSpeed: RotationalSpeed.FromRevolutionsPerMinute(15),
            homingSpeed: RotationalSpeed.FromDegreesPerSecond(100),
            maxAcceleration: RotationalAcceleration.FromDegreesPerSecondSquared(2000));

        AxisLinear x = new(
            "X",
            KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(0),
            PosMax: Length.FromMillimeters(400),
            PosAtMinEndstop: Length.FromMillimeters(0),
            PosAtMaxEndstop: Length.FromMillimeters(400),
            Pos: Length.FromMillimeters(5));

        AxisLinear y = new(
            "Y",
            KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(0),
            PosMax: Length.FromMillimeters(300),
            PosAtMinEndstop: Length.FromMillimeters(0),
            PosAtMaxEndstop: Length.FromMillimeters(300),
            Pos: Length.FromMillimeters(5));

        AxisLinear z = new(
            "Z",
            KinematicSystemId: 0,
            PosMin: Length.FromMillimeters(0),
            PosMax: Length.FromMillimeters(200),
            PosAtMinEndstop: Length.FromMillimeters(0),
            PosAtMaxEndstop: Length.FromMillimeters(200));


        const uint mainMachineId = 0;
        CommunicatorDefinition mainCommunicator = new SerialPortDefinition(0, "Octopus Pro USB", "COM3");

        engine.AddMachineQueue(mainMachine);

        Result<BoardIdentity> identity = await engine.ConnectBoardAsync(mainMachineId, mainCommunicator);
        if (identity.IsError)
        {
            Log(identity.Exception!.Message);
            return;
        }

        // The X and Y endstops are on the Octopus Pro's ENDSTOP_0 (PG6) and ENDSTOP_1 (PG9) inputs.
        engine.EnqueueCommand(mainMachineId, new AddCommunicatorDefinitionCommand(mainCommunicator, CommandSource.Here("MainViewModel.cs")));
        engine.EnqueueCommand(mainMachineId, new AddBoardCommand(
            new Board("BTT Octopus Pro V1.0", mainCommunicator.Id, identity.Value!), CommandSource.Here("MainViewModel.cs")));
        engine.EnqueueCommand(mainMachineId, new AddPinCommand(
            new Pin("PG6", "X Endstop Pin", boardId: 0, isOutput: false, isDigital: true), CommandSource.Here("MainViewModel.cs")));
        engine.EnqueueCommand(mainMachineId, new AddPinCommand(
            new Pin("PG9", "Y Endstop Pin", boardId: 0, isOutput: false, isDigital: true), CommandSource.Here("MainViewModel.cs")));

        Result boardAdded = await engine.WhenAllCommandsComplete(mainMachineId);
        if (boardAdded.IsError)
        {
            Log(boardAdded.Exception!.Message);
            return;
        }

        IEnumerable<IPin> pins = engine.GetMachine(mainMachineId)!.CurrentState.Entities.Pins.Values;
        IPin endstopPinX = pins.First(pin => pin.Name == "X Endstop Pin");
        IPin endstopPinY = pins.First(pin => pin.Name == "Y Endstop Pin");
        IoDeviceKey endstopInputX = new(IoDeviceType.Endstop, 0);
        IoDeviceKey endstopInputY = new(IoDeviceType.Endstop, 1);
        Endstop endstopX = new("X Endstop", endstopInputX, isMinEndstop: true);
        Endstop endstopY = new("Y Endstop", endstopInputY, isMinEndstop: true);
        EndstopSet endstopSetX = EndstopSet.MinOnly(0);
        EndstopSet endstopSetY = EndstopSet.MinOnly(1);

        List<ICommand> commands =
        [
            new AddIoDeviceCommand(new DigitalInput(endstopInputX, "X Endstop", endstopPinX), CommandSource.Here("MainViewModel.cs")),
            new AddIoDeviceCommand(new DigitalInput(endstopInputY, "Y Endstop", endstopPinY), CommandSource.Here("MainViewModel.cs")),
            new AddEndstopCommand(endstopX, CommandSource.Here("MainViewModel.cs")),
            new AddEndstopCommand(endstopY, CommandSource.Here("MainViewModel.cs")),
            new AddLinearAxisCommand(x, CommandSource.Here("MainViewModel.cs")),
            new AddLinearAxisCommand(y, CommandSource.Here("MainViewModel.cs")),
            new AddLinearAxisCommand(z, CommandSource.Here("MainViewModel.cs")),
            new AddActuatorRotationalCommand(stepperMotorProximal, CommandSource.Here("MainViewModel.cs")),
            new AddActuatorRotationalCommand(stepperMotorDistal, CommandSource.Here("MainViewModel.cs")),
            new AddKinematicsCommand(kinematics, [], [0, 1], [0, 1], [], [endstopSetX, endstopSetY], CommandSource.Here("MainViewModel.cs")),
        ];

        engine.EnqueueCommands(mainMachineId, commands);
        Result setupDone = await engine.WhenAllCommandsComplete(mainMachineId);
        if (setupDone.IsError)
        {
            Log(setupDone.Exception!.Message);
            return;
        }

        Result<MoveCommand> moveCommand1 = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty
                .Add(0, Length.FromMillimeters(10))
                .Add(1, Length.FromMillimeters(59)),
            Speed.FromMillimetersPerSecond(10),
            null,
            null,
            absoluteMove: true,
            CommandSource.Here("MainViewModel.cs"));
        Debug.Assert(moveCommand1.IsSuccess);

        Result<MoveCommand> moveCommand2 = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty
                .Add(0, Length.FromMillimeters(5))
                .Add(1, Length.FromMillimeters(5)),
            Speed.FromMillimetersPerSecond(100),
            null,
            null,
            absoluteMove: true,
            CommandSource.Here("MainViewModel.cs"));
        Debug.Assert(moveCommand2.IsSuccess);

        List<ICommand> moveCommands = [moveCommand1.Value, moveCommand2.Value];
        engine.EnqueueCommands(mainMachineId, moveCommands);

    }

    [RelayCommand]
    public void TestMoveQueue()
    {
        const uint mainMachineId = 0;

        MotionSystemPrecisions precisions = new(
            Length.FromMillimeters(0.0001),
            Angle.FromDegrees(0.001),
            Duration.FromMicroseconds(10));

        Machine mainMachine = new(
            "Binter Printer",
            DisplayUnits.DefaultMetric,
            logger,
            precisions);

        engine.AddMachineQueue(mainMachine);

        MachineStatePredicted currentMachine = engine.GetMachine(mainMachineId)!.CurrentState;
        CompositeKinematicSystem kinematicSystem1 = currentMachine.MotionSystem.CompositeKinematicSystem;
        MoveQueue queue = new();
        Result<Move> move1 = Move.New(
            precisions,
            kinematicSystem1,
            currentMachine.Entities,
            [Length.FromMillimeters(5), Length.FromMillimeters(5)],
            [],
            [Length.FromMillimeters(10), Length.FromMillimeters(59)],
            [],
            Speed.FromMillimetersPerSecond(10),
            null);
        Debug.Assert(move1.IsSuccess);

        Result<Move> move2 = Move.New(
            precisions,
            kinematicSystem1,
            currentMachine.Entities,
            [Length.FromMillimeters(10), Length.FromMillimeters(59)],
            [],
            [Length.FromMillimeters(5), Length.FromMillimeters(5)],
            [],
            Speed.FromMillimetersPerSecond(10),
            null);
        Debug.Assert(move2.IsSuccess);

        queue.Add(move1.Value);
        queue.Add(move2.Value);

        Stopwatch stopwatch = Stopwatch.StartNew();
        queue.SolveAllMoves(
            new MotionSystemPrecisions(
                Length.FromMillimeters(0.01),
                Angle.FromDegrees(0.05),
                Duration.FromSeconds(0.0001)));
        stopwatch.Stop();

        long millis1 = stopwatch.ElapsedMilliseconds;

        queue.TryWriteToCsv(
            "C:\\Users\\binte\\Downloads\\MoveQueueWithJunctionLimitsSimplified.csv",
            kinematicSystem1,
            currentMachine.Entities,
            writeSimplifiedPoints: true);
    }

    [RelayCommand]
    public void OpenSettingsWindow()
    {
        AppSettings appSettingsCopy = AppSettings.Copy();
        SettingsViewModel viewModel = new(appSettingsCopy);
        SettingsWindow settingsWindow = new(viewModel);
        bool? dialogResult = settingsWindow.ShowDialog();

        // Update settings but only if the user clicked OK.
        if (dialogResult is not null && dialogResult.Value)
            AppSettings = viewModel.Settings;
    }
}