using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;

namespace EpsilonCore.Commands.TriggerCommands;

/// <summary>
/// Adds a <see cref="Trigger"/> to a machine. The trigger starts running when this command resolves.
/// Startup scripts should add their triggers before any board, setup or motion command, so the triggers are running
/// before anything can fault.
/// </summary>
/// <param name="Trigger">The trigger to add.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddTriggerCommand(Trigger Trigger, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Add trigger '{Trigger.Name}'";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (initialMachine.Triggers.ContainsKey(Trigger.Id))
            return QueuedCommand.Error(this, $"Trigger {Trigger.Id} has already been added to machine '{initialMachine.Name}'");

        if (Trigger.IsTimer && Trigger.Period!.Value.Seconds <= 0)
            return QueuedCommand.Error(this, "A timer trigger's period must be positive");

        if (!Trigger.IsTimer && Trigger.EventType == typeof(TimerTickEvent))
            return QueuedCommand.Error(this, $"Use {nameof(Machines.Triggers.Trigger)}.{nameof(Machines.Triggers.Trigger.OnTimer)} to create a timer trigger");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Triggers = initialMachine.Triggers.Add(Trigger.Id, Trigger)
        };
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}

/// <summary>
/// Turns a <see cref="Trigger"/> on or off when this command resolves. Turning a trigger on also re-arms it: a
/// <see cref="TriggerMode.Once"/> trigger can fire again and a trigger turned off by a fault in its
/// <see cref="Trigger.DisableOnFault"/> runs again. Cooldowns are kept.
/// </summary>
/// <param name="TriggerId">Id of the trigger.</param>
/// <param name="Enabled">True to turn the trigger on, false to turn it off.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetTriggerEnabledCommand(uint TriggerId, bool Enabled, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"{(Enabled ? "Enable" : "Disable")} trigger {TriggerId}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Triggers.TryGetValue(TriggerId, out Trigger? trigger))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't have trigger {TriggerId}");

        // Never unnecessary: a new revision re-arms the trigger even if it is already enabled.
        Trigger changed = trigger with { Enabled = Enabled, Revision = trigger.Revision + 1 };
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Triggers = initialMachine.Triggers.SetItem(TriggerId, changed)
        };
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}

/// <summary>
/// Removes a <see cref="Trigger"/> from a machine when this command resolves.
/// </summary>
/// <param name="TriggerId">Id of the trigger.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record RemoveTriggerCommand(uint TriggerId, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Remove trigger {TriggerId}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Triggers.ContainsKey(TriggerId))
            return QueuedCommand.Unnecessary(this, $"Machine '{initialMachine.Name}' doesn't have trigger {TriggerId}");

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Triggers = initialMachine.Triggers.Remove(TriggerId)
        };
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}
