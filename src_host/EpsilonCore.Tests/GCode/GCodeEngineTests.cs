using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using EpsilonCore.Tests.Fakes;
using EpsilonCore.Units;
using EpsilonGCodeInterpreter;
using EpsilonProtocol;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.GCode;

/// <summary>
/// G-code run by the engine on the real firmware core (<see cref="FakeBoard"/>): commands bind where the planner gets
/// to them, a bind error stops the program there, and the queued pause and emergency stop act when the queue reaches
/// them.
/// </summary>
public sealed class GCodeEngineTests : IDisposable
{
    /// <summary>
    /// How long a step may take before the test fails.
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Collects the engine's messages.
    /// </summary>
    private readonly CollectingLogger logger = new();

    /// <summary>
    /// The engine.
    /// </summary>
    private readonly EpsilonEngine engine;

    /// <summary>
    /// The machine, a SCARA arm with drivers.
    /// </summary>
    private readonly Machine machine;

    /// <summary>
    /// The board, running the firmware core.
    /// </summary>
    private readonly FakeBoard board;

    /// <summary>
    /// Starts an engine with one machine on a fake board.
    /// </summary>
    public GCodeEngineTests()
    {
        engine = new EpsilonEngine(logger, new EngineOptions { PlannerWorkerCount = 1, PinIoThread = false });
        machine = new Machine("Test Machine", DisplayUnits.DefaultMetric, logger, MotionSystemPrecisions.New);
        engine.AddMachineQueue(machine);
        board = new FakeBoard { MachineId = machine.Id, Name = "Fake Board" };
        Assert.True(engine.AddCommunicator(machine.Id, board).IsSuccess);
    }

    /// <summary>
    /// Stops the engine and the board.
    /// </summary>
    public void Dispose()
    {
        engine.Dispose();
        board.Dispose();
    }

    /// <summary>
    /// A program with modes runs: relative moves count from where the moves before them end.
    /// </summary>
    [Fact]
    public async Task ProgramRuns()
    {
        await SetUp();
        Enqueue("G21 G90\nG1 X50 Y10 F1200 ; first\nG91\nG1 Y10\nG4 P50\nM400");

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        AssertAt(50, 20);
        Assert.False(machine.Faults.Any, Log());
        Assert.Contains(board.ReceivedQueued, message => message.Definition.Name == nameof(CommandCode.DWELL));
    }

    /// <summary>
    /// A command that doesn't bind stops planning there with <see cref="FaultType.CommandInvalid"/>, naming its line;
    /// the commands before it still run.
    /// </summary>
    [Fact]
    public async Task BindErrorStopsTheProgram()
    {
        await SetUp();
        Enqueue("G1 X50 F1200\nG1 SPED=3\nG1 X40");

        await WaitUntil(() => machine.Faults.IsLatched(FaultType.CommandInvalid), "the bind error");
        await WaitUntil(() => Math.Abs(machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters - 50) < 1e-6, "the first move");
        await Task.Delay(200);

        AssertAt(50, 10);
        Assert.Contains(logger.Messages, message => message.Contains("SPED") && message.Contains("line 2 of `test.gcode`"));
    }

    /// <summary>
    /// M25 pauses once the moves before it have run; resuming runs the rest from where it stopped.
    /// </summary>
    [Fact]
    public async Task QueuedPausePausesWhenReached()
    {
        await SetUp();
        Enqueue("G1 X50 F1200\nM25\nG1 X40");

        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the pause");
        // A pause reads the axes from where the steppers stopped: on whole microsteps (about 0.06 mm on this arm).
        Assert.Equal(50, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 0.06);
        Assert.Equal(10, machine.CurrentState.Entities.AxesLinear[1].Pos!.Value.Millimeters, 0.06);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ResumeImmediateCommand()));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
        Assert.Equal(40, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 6);
        Assert.Equal(10, machine.CurrentState.Entities.AxesLinear[1].Pos!.Value.Millimeters, 0.06);
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// M112 stops every board once the queue reaches it, after the moves before it.
    /// </summary>
    [Fact]
    public async Task QueuedEmergencyStopStopsWhenReached()
    {
        await SetUp();
        Enqueue("G1 X50 F1200\nM400\nM112\nG1 X40");

        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.EmergencyStopped, "the emergency stop");
        Assert.Contains(board.ReceivedQueued, message => message.Definition.Name == nameof(CommandCode.QUEUED_EMERGENCY_STOP));
    }

    /// <summary>
    /// Translates G-code from <c>test.gcode</c> and enqueues it.
    /// </summary>
    /// <param name="gcode">The program.</param>
    private void Enqueue(string gcode)
    {
        Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(gcode, CommandSource.File("test.gcode"));
        Assert.True(commands.IsSuccess, commands.IsError ? commands.Exception.Message : "");
        engine.EnqueueCommands(machine.Id, commands.Value!);
    }

    /// <summary>
    /// Identifies the board and sets up the SCARA arm with drivers, homed at (40, 10).
    /// </summary>
    /// <returns>A task that completes once it is set up.</returns>
    private async Task SetUp()
    {
        Result<BoardIdentity> identity = await engine.IdentifyBoardAsync(machine.Id, TestMachines.COMMUNICATOR_ID);
        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        engine.EnqueueCommands(machine.Id, TestMachines.ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Checks where X and Y are.
    /// </summary>
    /// <param name="x">X in millimetres.</param>
    /// <param name="y">Y in millimetres.</param>
    private void AssertAt(double x, double y)
    {
        Assert.Equal(x, machine.CurrentState.Entities.AxesLinear[0].Pos!.Value.Millimeters, 6);
        Assert.Equal(y, machine.CurrentState.Entities.AxesLinear[1].Pos!.Value.Millimeters, 6);
    }

    /// <summary>
    /// Waits for a task, failing the test (with the log) if it times out or fails.
    /// </summary>
    /// <param name="task">The task.</param>
    /// <returns>A task that completes when it has.</returns>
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
    /// <param name="what">What is being waited for.</param>
    /// <returns>A task that completes once it holds.</returns>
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
