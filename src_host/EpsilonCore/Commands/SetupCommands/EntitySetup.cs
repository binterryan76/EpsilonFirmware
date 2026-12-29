using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonProtocol;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Produces an entity's setup again from the entity as it is stored, by its <see cref="EntityKey"/>: the board
/// messages that set it up (built by its Add command's <c>CreateMessages</c>, which the Add command itself sends, so
/// setting up and setting up again can't drift apart) and the Add command that would recreate it. Decided in
/// <c>Architecture Decisions/Tools and Detachable Hardware.md</c>.
/// </summary>
public static class EntitySetup
{
    /// <summary>
    /// Builds the board messages that set a stored entity up, as its Add command sent them. Boards, pins, I/O devices
    /// (but temperature controlled outputs), endstops, axes, heaters, extruders, Z probes, tools, stepper drivers (set
    /// up with their stepper) and communicator definitions send nothing (the board sets GPIOs up on first use, and the
    /// host does homing, probing and extrusion); thermometers send <c>CONFIG_THERMISTOR</c>, temperature controllers
    /// <c>CONFIG_HEATER</c>, temperature controlled outputs <c>CONFIG_TEMPERATURE_FAN</c>, and driven steppers their
    /// driver's setup and <c>CONFIG_STEPPER</c>. The machine's stop tail isn't one entity's: see
    /// <see cref="StopTailMessages"/>. Setting up a board again sends its entities' messages with thermometers before
    /// temperature controllers and temperature controlled outputs, which read them.
    /// </summary>
    /// <param name="entities">The entities the entity is stored in.</param>
    /// <param name="key">The entity's key.</param>
    /// <returns>The messages in sending order (possibly none), or why they can't be built: a
    /// <see cref="KeyNotFoundException"/> if nothing has the key, an <see cref="ArgumentException"/> for a
    /// <c>default</c> key.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, EntityKey key)
    {
        Result<object> found = entities.Find(key);
        if (found.IsError)
            return found.Exception!;
        return key switch
        {
            BoardKey or PinKey or EndstopKey or AxisLinearKey or AxisRotationalKey or HeaterKey
                or ExtruderKey or ZProbeKey or ToolKey or StepperDriverKey or CommunicatorKey or KinematicsKey => Array.Empty<BoardMessage>(),
            TempControllerKey controller => AddTempControllerCommand.CreateMessages(entities, controller),
            IoDeviceKey device => AddIoDeviceCommand.CreateMessages(entities, device),
            ActuatorLinearKey actuator => AddActuatorLinearCommand.CreateMessages(entities, actuator),
            ActuatorRotationalKey actuator => AddActuatorRotationalCommand.CreateMessages(entities, actuator),
            ThermometerKey thermometer => AddThermometerCommand.CreateMessages(entities, thermometer),
        };
    }

    /// <summary>
    /// Builds <c>CONFIG_STOP_TAIL</c> for every board with steppers: the stop tail depends on every stepper of the
    /// machine, so it is set up for all boards rather than by one entity.
    /// </summary>
    /// <param name="entities">The machine's entities.</param>
    /// <returns>The messages in order of board id (none without driven steppers), or why one can't be built.</returns>
    public static Result<BoardMessage[]> StopTailMessages(Entities entities) => StepperSetup.StopTailMessages(entities);

    /// <summary>
    /// Builds everything that sets one board up again, as when it is reattached: every stored entity's
    /// <see cref="CreateMessages"/> that goes to it (thermometers before temperature controllers and I/O devices, which
    /// read them), then its stop tail.
    /// </summary>
    /// <param name="entities">The machine's entities.</param>
    /// <param name="communicatorId">The board's communicator id.</param>
    /// <returns>The messages, in sending order, or why one can't be built.</returns>
    public static Result<BoardMessage[]> BoardMessages(Entities entities, uint communicatorId)
    {
        List<BoardMessage> messages = [];
        foreach (EntityKey key in entities.Keys.OrderBy(key => key is TempControllerKey or IoDeviceKey ? 1 : 0))
        {
            Result<BoardMessage[]> created = CreateMessages(entities, key);
            if (created.IsError)
                return created.Exception;
            messages.AddRange(created.Value!.Where(message => message.CommunicatorId == communicatorId));
        }
        Result<BoardMessage[]> tails = StopTailMessages(entities);
        if (tails.IsError)
            return tails.Exception;
        messages.AddRange(tails.Value!.Where(message => message.CommunicatorId == communicatorId));
        return messages.ToArray();
    }

    /// <summary>
    /// Returns the Add command that would recreate a stored entity as it is configured (see each entity's
    /// <c>ToSetupCommand</c>), for exporting a machine as a setup script.
    /// </summary>
    /// <param name="entities">The entities the entity is stored in.</param>
    /// <param name="key">The entity's key.</param>
    /// <returns>The command, or why there is none: a <see cref="KeyNotFoundException"/> if nothing has the key, an
    /// <see cref="ArgumentException"/> for a <c>default</c> key, an <see cref="InvalidOperationException"/> for an
    /// extruder's kinematics, which its extruder's command recreates.</returns>
    public static Result<ICommand> ToSetupCommand(Entities entities, EntityKey key)
    {
        Result<object> found = entities.Find(key);
        if (found.IsError)
            return found.Exception!;
        if (key is KinematicsKey kinematicsKey)
            return entities.Kinematics[kinematicsKey.Id].ToSetupCommand();
        ICommand command = key switch
        {
            BoardKey board => entities.Boards[board.Id].ToSetupCommand(),
            PinKey pin => entities.Pins[pin.Id].ToSetupCommand(),
            TempControllerKey controller => entities.TempControllers[controller.Id].ToSetupCommand(),
            IoDeviceKey device => entities.IoDevices[device].ToSetupCommand(),
            EndstopKey endstop => entities.Endstops[endstop.Id].ToSetupCommand(),
            ActuatorLinearKey actuator => entities.ActuatorsLinear[actuator.Id].ToSetupCommand(),
            ActuatorRotationalKey actuator => entities.ActuatorsRotational[actuator.Id].ToSetupCommand(),
            AxisLinearKey axis => entities.AxesLinear[axis.Id].ToSetupCommand(),
            AxisRotationalKey axis => entities.AxesRotational[axis.Id].ToSetupCommand(),
            HeaterKey heater => entities.Heaters[heater.Id].ToSetupCommand(),
            ThermometerKey thermometer => entities.Thermometers[thermometer.Id].ToSetupCommand(),
            ExtruderKey extruder => entities.Extruders[extruder.Id].ToSetupCommand(),
            ZProbeKey probe => entities.ZProbes[probe.Id].ToSetupCommand(),
            ToolKey tool => entities.Tools[tool.Id].ToSetupCommand(),
            StepperDriverKey driver => entities.StepperDrivers[driver.Id].ToSetupCommand(),
            CommunicatorKey communicator => entities.Communicators[communicator.Id].ToSetupCommand(),
            // Handled above: an extruder's kinematics has no command of its own.
            KinematicsKey => throw new InvalidOperationException("Kinematics are handled before the switch"),
        };
        return new Result<ICommand>(command);
    }
}
