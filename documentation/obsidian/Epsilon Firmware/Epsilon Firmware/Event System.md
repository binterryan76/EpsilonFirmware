Triggers let users make more interesting machines because code runs when special conditions are met. They are also how the user interface is notified when the machine changes state (for example, when an axis is added or the machine stops). The machine's state can be read inside a trigger's condition and effect.

There are no public C# events except `EpsilonEngine.MachineAdded`. Everything that happens to a machine is observed through triggers, which are added with queued commands and take effect when those commands resolve. See [[Machine refactor, Faults, and Triggers]] for the design.

```csharp
Trigger trigger = Trigger.On<FaultDetectedEvent>(
    "Warn about heater faults",
    condition: (e, machine) => e.Fault.Type == FaultType.HeaterRunaway,
    effect: (e, machine) => machine.CurrentState.ResultMessageLogger.Log($"Heater fault: {e.Fault.Message}"))
    with { Cooldown = Duration.FromSeconds(30) };
Engine.EnqueueCommand(machine.Id, new AddTriggerCommand(trigger));

Engine.EnqueueCommand(machine.Id, new AddTriggerCommand(
    Trigger.OnTimer("Daemon", Duration.FromSeconds(1), null, (e, machine) => { /* runs every second */ })));
```

## Event Types
Event types are kept generic, so one type covers many kinds of hardware.
- `CommandQueuedEvent`
- `CommandSentEvent`
- `CommandResolvedEvent`
- `CommandFailedEvent`
- `FaultDetectedEvent`
- `StatusChangedEvent`
- `BoardStatusEvent`
- `TimerTickEvent` (only delivered to the timer trigger that ticked)

Digital input and measurement events are planned; see [[To Do]].

## Trigger Options
- `Mode`: `Every` (default), `Once` or `OnRisingEdge`.
- `Cooldown`: minimum time between firings.
- `DisableOnFault`: fault types that turn the trigger off. Re-arm it with `SetTriggerEnabledCommand`.
- Turn triggers on or off with `SetTriggerEnabledCommand` and remove them with `RemoveTriggerCommand`.

Conditions and effects run on a dedicated trigger thread. Effects can be slow and can queue commands or send immediate commands. A `ClearFaultsImmediateCommand` sent from a trigger is automatic, so the machine's fault policy decides which faults it may clear.
