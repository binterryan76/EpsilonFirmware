using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using EpsilonCore.Tests.Fakes;
using EpsilonCore.Units;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Engine;

/// <summary>
/// Runs the real <see cref="EpsilonEngine"/> (planner and I/O threads) against a <see cref="FakeBoard"/>.
/// Each test gets its own engine, machine and board.
/// </summary>
public sealed class EngineTests : IDisposable
{
    /// <summary>
    /// How long to wait for the engine before failing a test.
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly CollectingLogger logger = new();
    private readonly EpsilonEngine engine;
    private readonly Machine machine;
    private readonly FakeBoard board;

    /// <summary>
    /// Creates an engine with one machine connected to one fake board. Nothing is set up on the machine yet.
    /// </summary>
    public EngineTests()
    {
        engine = new EpsilonEngine(logger, new EngineOptions { PlannerWorkerCount = 1, PinIoThread = false });
        machine = new Machine("Test Machine", DisplayUnits.DefaultMetric, logger, MotionSystemPrecisions.New);
        engine.AddMachineQueue(machine);
        board = new FakeBoard { MachineId = machine.Id, Name = "Fake Board" };
        Assert.True(engine.AddCommunicator(machine.Id, board).IsSuccess);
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
    /// Commands run in order, each queued packet gets its own sequence number and a timing header, and the machine
    /// keeps running.
    /// </summary>
    [Fact]
    public async Task CommandsRunInOrder()
    {
        await SetUpBoardAndPin();
        engine.EnqueueCommands(machine.Id, [Blink(1), Blink(2), Blink(3)]);

        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        IReadOnlyList<DataPacket> blinks = board.ReceivedQueued;
        Assert.Equal(3, blinks.Count);
        Assert.All(blinks, packet => Assert.Equal((byte)CommandCode.BLINK_PIN, packet.CommandCode));
        Assert.Equal(3, blinks.Select(packet => packet.SequenceNumber).Distinct().Count());

        // The blink count (uint32) follows the 9 byte timing header and the pin id.
        Assert.Equal<uint>([1, 2, 3], blinks.Select(packet => BitConverter.ToUInt32(packet.Payload[(CommandTiming.LENGTH + 1)..])));
        Assert.All(blinks, packet => Assert.True(packet.Payload[0] is (byte)CommandTimingMode.AfterPrevious or (byte)CommandTimingMode.AtClock));

        Assert.Equal(MachineQueueStatus.Running, engine.GetMachineQueueStatus(machine.Id));
        Assert.False(machine.Faults.Any);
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

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ClearFaultsCommand()));
        engine.EnqueueCommand(machine.Id, Blink(3));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));

        Assert.Equal<uint>([1, 3], board.ReceivedQueued.Select(packet => BitConverter.ToUInt32(packet.Payload[(CommandTiming.LENGTH + 1)..])));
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
        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ClearFaultsCommand()));
        Assert.False(machine.Faults.Any);
        engine.EnqueueCommand(machine.Id, Blink(3));
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Pausing waits for the board to report it paused; resuming lets commands run again.
    /// </summary>
    [Fact]
    public async Task PauseAndResume()
    {
        await SetUpBoardAndPin();

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new PauseCommand()));
        await WaitUntil(() => engine.GetMachineQueueStatus(machine.Id) == MachineQueueStatus.Paused, "the machine to pause");
        Assert.Equal(BoardRunState.Paused, board.State);

        await ExpectSuccess(engine.SendImmediateAsync(machine.Id, new ResumeCommand()));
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
        engine.EnqueueCommands(machine.Id,
        [
            new AddBoardCommand(TestMachines.Board()),
            new AddPinCommand(TestMachines.OutputPin()),
        ]);
        await ExpectSuccess(engine.WhenAllCommandsComplete(machine.Id));
    }

    /// <summary>
    /// Creates a short blink of pin 0.
    /// </summary>
    /// <param name="count">Number of blinks, which identifies the packet.</param>
    /// <returns>The command.</returns>
    private static BlinkPinCommand Blink(uint count) =>
        new(0, count, Duration.FromMilliseconds(1), Duration.FromMilliseconds(1));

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
