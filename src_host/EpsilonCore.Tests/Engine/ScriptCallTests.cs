using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Engine;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using EpsilonCore.Scripting;
using EpsilonCore.Tests.Fakes;
using EpsilonCore.Tests.Scripting;
using EpsilonCore.Units;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Engine;

/// <summary>
/// Tests for script calls on the engine (<see cref="RunScriptCommand"/>): each call runs in its own frame of the call
/// stack, so its commands run at the call; scripts can wait for their own commands; failures, the depth limit and
/// faults stop them. The scripts are C# functions (<see cref="DelegateScriptRunner"/>), and blinks on the
/// <see cref="FakeBoard"/> show the order commands ran in.
/// </summary>
public sealed class ScriptCallTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly CollectingLogger logger = new();
    private readonly EpsilonEngine engine;
    private readonly Machine machine;
    private readonly FakeBoard board;

    /// <summary>
    /// Creates an engine with one machine on a fake board.
    /// </summary>
    public ScriptCallTests()
    {
        engine = new EpsilonEngine(logger, new EngineOptions { PlannerWorkerCount = 1, PinIoThread = false });
        machine = new Machine("Test Machine", DisplayUnits.DefaultMetric, logger, MotionSystemPrecisions.New);
        engine.AddMachineQueue(machine);
        board = new FakeBoard { MachineId = machine.Id, Name = "Fake Board" };
        Assert.True(engine.AddCommunicator(machine.Id, board).IsSuccess);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        engine.Dispose();
        board.Dispose();
    }

    /// <summary>
    /// A script's commands run at its call: after the commands before it and before the ones after it, even though
    /// they are enqueued later. A script it calls runs in a frame on top.
    /// </summary>
    [Fact]
    public async Task ScriptCommandsRunAtTheCall()
    {
        await SetUp(new()
        {
            ["Outer"] = call => Combine(call.Enqueue(Blink(2)), call.Enqueue(new RunScriptCommand("Inner")), call.Enqueue(Blink(4))),
            ["Inner"] = call => call.Enqueue([Blink(3)]),
        });

        engine.EnqueueCommands(machine.Id, [Blink(1), new RunScriptCommand("Outer", Source: CommandSource.File("print.gcode", 7)), Blink(5)]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal<ulong>([1, 2, 3, 4, 5], BlinkCounts());
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A G-code script runs at its call like a C# script, with no script runner: its commands, translated when it was
    /// registered, go into the call's frame, between the commands before and after the call.
    /// </summary>
    [Fact]
    public async Task GCodeScriptsRunAtTheCall()
    {
        await SetUp([]);
        engine.ScriptRunner = null;
        Result<IReadOnlyList<IUnboundCommand>> gcode = EpsilonGCodeInterpreter.GCodeInterpreter.Translate("G4 P5\nG4 P6\n", CommandSource.File("hook.gcode"));
        Assert.True(gcode.IsSuccess);

        engine.EnqueueCommands(machine.Id,
        [
            new AddScriptCommand(GCodeScript.Create("Hook", "G4 P5\nG4 P6\n", gcode.Value!, "hook.gcode")),
            Blink(1),
            new RunScriptCommand("Hook", Source: CommandSource.File("print.gcode", 3)),
            Blink(2),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        List<string> order = [.. board.ReceivedQueued
            .Where(message => message.Definition.Name is nameof(CommandCode.BLINK_PIN) or nameof(CommandCode.DWELL))
            .Select(message => message.Definition.Name)];
        Assert.Equal([nameof(CommandCode.BLINK_PIN), nameof(CommandCode.DWELL), nameof(CommandCode.DWELL), nameof(CommandCode.BLINK_PIN)], order);
        Assert.Equal<ulong>([1, 2], BlinkCounts());
        Assert.False(machine.Faults.Any, Log());
    }

    /// <summary>
    /// A script can wait for its own commands to run (to read what they measured) while the commands after its call
    /// wait for it, then carry on.
    /// </summary>
    [Fact]
    public async Task ScriptsCanWaitForTheirOwnCommands()
    {
        List<ulong>? seen = null;
        await SetUp(new()
        {
            ["Wait"] = call =>
            {
                call.Enqueue(Blink(2));
                Result waited = call.WhenCommandsComplete().GetAwaiter().GetResult();
                seen = BlinkCounts();
                return waited.IsError ? waited : call.Enqueue(Blink(3));
            },
        });

        engine.EnqueueCommands(machine.Id, [Blink(1), new RunScriptCommand("Wait"), Blink(4)]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal<ulong>([1, 2], seen!);
        Assert.Equal<ulong>([1, 2, 3, 4], BlinkCounts());
    }

    /// <summary>
    /// A script that fails stops planning with <see cref="FaultType.ScriptFailed"/>: what it enqueued before failing
    /// still runs, the commands after its call don't, and the message names the call.
    /// </summary>
    [Fact]
    public async Task FailingScriptsStopPlanning()
    {
        await SetUp(new()
        {
            ["Fail"] = call =>
            {
                call.Enqueue(Blink(2));
                return new InvalidOperationException("out of filament");
            },
        });

        engine.EnqueueCommands(machine.Id, [Blink(1), new RunScriptCommand("Fail", Source: CommandSource.File("print.gcode", 3)), Blink(3)]);
        await WaitUntil(() => machine.Faults.Active.ContainsKey(FaultType.ScriptFailed), "the script to fail");
        await WaitUntil(() => BlinkCounts().Count >= 2, "the script's blink");
        await Task.Delay(100);

        Assert.Equal<ulong>([1, 2], BlinkCounts());
        Assert.Contains("out of filament", machine.Faults.Active[FaultType.ScriptFailed].Message);
        Assert.Contains("line 3 of `print.gcode`", machine.Faults.Active[FaultType.ScriptFailed].Message);
    }

    /// <summary>
    /// A script that calls itself forever fails once the call stack is <see cref="Constants.MAX_SCRIPT_CALL_DEPTH"/>
    /// calls deep.
    /// </summary>
    [Fact]
    public async Task CallsDeeperThanTheLimitFail()
    {
        int calls = 0;
        await SetUp(new()
        {
            ["Recurse"] = call =>
            {
                Interlocked.Increment(ref calls);
                return call.Enqueue(new RunScriptCommand("Recurse"));
            },
        });

        engine.EnqueueCommand(machine.Id, new RunScriptCommand("Recurse"));
        await WaitUntil(() => machine.Faults.Active.ContainsKey(FaultType.ScriptFailed), "the depth limit");

        Assert.Equal(Constants.MAX_SCRIPT_CALL_DEPTH, calls);
        Assert.Contains("deep", machine.Faults.Active[FaultType.ScriptFailed].Message);
    }

    /// <summary>
    /// An emergency stop cancels a running script: its token is cancelled, its later enqueues are refused, and
    /// nothing after its call runs.
    /// </summary>
    [Fact]
    public async Task EmergencyStopCancelsScripts()
    {
        using SemaphoreSlim started = new(0);
        Result? lateEnqueue = null;
        await SetUp(new()
        {
            ["Wait"] = call =>
            {
                started.Release();
                call.Cancellation.WaitHandle.WaitOne(Timeout);
                lateEnqueue = call.Enqueue(Blink(2));
                return Result.Success;
            },
        });

        engine.EnqueueCommands(machine.Id, [Blink(1), new RunScriptCommand("Wait"), Blink(3)]);
        Assert.True(await started.WaitAsync(Timeout), Log());
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new EpsilonCore.Commands.ImmediateCommands.EmergencyStopImmediateCommand()));
        await WaitUntil(() => lateEnqueue is not null, "the script to see it was cancelled");
        await Task.Delay(100);

        Assert.True(lateEnqueue!.Value.IsError);
        Assert.Equal<ulong>([1], BlinkCounts());
    }

    /// <summary>
    /// Identifies the board, adds it and the blink pin, and registers the scripts.
    /// </summary>
    /// <param name="scripts">Each script's body by name.</param>
    /// <returns>A task that completes once the setup has run.</returns>
    private async Task SetUp(Dictionary<string, Func<ScriptCall, Result>> scripts)
    {
        DelegateScriptRunner runner = new(scripts);
        engine.ScriptRunner = runner;

        Result<BoardIdentity> identity = await engine.IdentifyBoardAsync(machine.Id, TestMachines.COMMUNICATOR_ID);
        Assert.True(identity.IsSuccess, identity.IsError ? identity.Exception!.Message : null);
        engine.EnqueueCommands(machine.Id,
        [
            new EpsilonCore.Commands.SetupCommands.AddBoardCommand(new Board("Test Board", TestMachines.COMMUNICATOR_ID, identity.Value!)),
            new EpsilonCore.Commands.SetupCommands.AddPinCommand(TestMachines.OutputPin()),
            .. runner.Scripts.Select(script => new AddScriptCommand(script)),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// The first error of several results, or success.
    /// </summary>
    /// <param name="results">The results.</param>
    /// <returns>The first error, or <see cref="Result.Success"/>.</returns>
    private static Result Combine(params Result[] results) =>
        results.FirstOrDefault(result => result.IsError);

    /// <summary>
    /// The blink counts the board received, in order.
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
    /// Waits for a task, failing the test if it times out or its result is an error.
    /// </summary>
    /// <param name="task">The task.</param>
    /// <returns>A task that completes once it succeeded.</returns>
    private async Task ExpectSuccess(Task<Result> task)
    {
        Task finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, $"Timed out.\n{Log()}");
        Result result = await task;
        Assert.True(result.IsSuccess, $"{(result.IsError ? result.Exception.Message : "")}\n{Log()}");
    }

    /// <summary>
    /// Waits until a condition holds, failing the test if it doesn't in time.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="what">What is waited for, for the failure message.</param>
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
    /// Everything logged, for failure messages.
    /// </summary>
    /// <returns>The log.</returns>
    private string Log() => string.Join("\n", logger.Messages);
}
