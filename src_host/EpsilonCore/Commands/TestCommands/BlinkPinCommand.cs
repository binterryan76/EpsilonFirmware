using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;
using EpsilonCore.Units;
using System.Diagnostics;
using UnitsNet;

namespace EpsilonCore.Commands.TestCommands;

public record BlinkPinCommand(
    uint PinId,
    UInt32 BlinkCount,
    Duration BlinkTimeHigh,
    Duration BlinkTimeLow,
    uint? LineNumber = null) : IScheduledCommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Blinks pin {PinId} {BlinkCount} times holding pin high for {BlinkTimeHigh} and low for {BlinkTimeLow}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (BlinkCount == 0)
            return QueuedCommand.Unnecessary(this, $"Blinking an pin 0 times is unnecessary");

        if (BlinkTimeHigh <= Duration.Zero)
            return QueuedCommand.Error(this, $"Durration high must be positive");

        if (BlinkTimeLow <= Duration.Zero)
            return QueuedCommand.Error(this, $"Durration low must be positive");

        bool success = initialMachine.Entities.Pins.TryGetValue(PinId, out Pin? pinToBlink);

        if (!success || pinToBlink is null)
            return QueuedCommand.Error(this, $"Pin {PinId} not assigned to machine '{initialMachine.Name}'");

        success = initialMachine.Entities.Boards.TryGetValue(pinToBlink.BoardId, out Board? board);

        if (!success || board is null)
            return QueuedCommand.Error(this, $"Board {pinToBlink.BoardId} not assigned to machine '{initialMachine.Name}'");

        if (BlinkTimeHigh <= Duration.Zero || BlinkTimeLow <= Duration.Zero)
            return QueuedCommand.Error(this, "The high and low times must be positive");

        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.BLINK_PIN),
            pinToBlink.BoardsPinId, BlinkCount, BlinkTimeHigh, BlinkTimeLow);

        Duration durationTotal = (BlinkTimeHigh + BlinkTimeLow) * BlinkCount;
        return (QueuedCommand.Success(this, initialMachine, initialMachine) with { ExpectedDuration = durationTotal })
            .WithMessages([message]);
    }
}
