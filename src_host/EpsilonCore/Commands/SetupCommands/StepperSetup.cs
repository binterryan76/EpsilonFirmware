using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Machines;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// What setting up a stepper gives: the stepper as added and a warning, if any.
/// </summary>
/// <param name="Stepper">The stepper with its driver's pins as added and its <see cref="IStepper.BoardStepper"/>.</param>
/// <param name="Warning">Why the setup is allowed but questionable, or null.</param>
internal sealed record StepperSetupResult(IStepper Stepper, string? Warning);

/// <summary>
/// Sets up stepper drivers and the steppers they drive: <see cref="ResolveDriver"/> checks a driver and resolves its
/// pins when it is added, <see cref="Configure"/> checks a stepper's driver and assigns it one of its board's steppers,
/// <see cref="CreateMessages"/> builds the board's setup (<c>CONFIG_TMC_UART</c> and <c>TMC_WRITE</c>s for a TMC2209,
/// then <c>CONFIG_STEPPER</c>) from the stepper and its driver as stored, and
/// <see cref="StopTailMessages"/> sends the machine's stop tail (the longest <see cref="StepperLimits.StopTailSeconds"/>
/// of its steppers) to every board with steppers. Used by <see cref="AddStepperDriverCommand"/>,
/// <see cref="ConfigureStepperDriverCommand"/>, <see cref="AddActuatorLinearCommand"/> and
/// <see cref="AddActuatorRotationalCommand"/>.
/// </summary>
internal static class StepperSetup
{
    /// <summary>
    /// The most steppers one board drives (the <c>steppers</c> mask of <c>MOVE</c> has 8 bits).
    /// </summary>
    public const int MAX_STEPPERS_PER_BOARD = 8;

    /// <summary>
    /// The enable pin id <c>CONFIG_STEPPER</c> sends for a driver without one.
    /// </summary>
    private const byte NO_PIN = 255;

    /// <summary>
    /// How long one <c>TMC_WRITE</c> is expected to take at <see cref="Tmc2209.DEFAULT_BAUD_RATE"/>: three datagrams
    /// with their echoes and replies (32 bytes) and the 8 quiet byte times the board waits before each. It takes
    /// longer in proportion at a slower rate.
    /// </summary>
    private static readonly Duration TmcWriteDuration = Duration.FromMilliseconds(6);

    /// <summary>
    /// Checks a stepper's driver as it is added and assigns it one of its board's steppers. A stepper without a
    /// <see cref="IStepper.DriverId"/> is returned unchanged. The driver must have been added on the stepper's board and
    /// not drive another stepper, and a TMC2209's registers must work out with the stepper's microstepping. Warns when
    /// steppers end up on more than one board: they then move together only as well as clock sync keeps the boards
    /// together.
    /// </summary>
    /// <param name="machine">The machine it is added to.</param>
    /// <param name="stepper">The stepper, with its new id.</param>
    /// <returns>The stepper as added and any warning; or why it can't be set up.</returns>
    public static Result<StepperSetupResult> Configure(MachineStatePredicted machine, IStepper stepper)
    {
        if (stepper.DriverId is not uint driverId)
            return new StepperSetupResult(stepper, null);

        StepperLimits limits = stepper.Limits;
        if (!(limits.MaxSquareCornerSpeed > 0) || !(limits.StopTailDeceleration > 0) || !(limits.BabystepSpeed > 0) ||
            !(limits.BabystepAcceleration > 0))
            return new ArgumentException($"Stepper '{stepper.Name}' needs a max square corner speed, stop tail deceleration, babystep speed and babystep acceleration above 0.");
        if (limits.InstantStopSpeed < limits.MaxSquareCornerSpeed)
            return new ArgumentException($"The instant-stop speed of stepper '{stepper.Name}' can't be below its max square corner speed: a corner taken at that speed already stops it at once.");
        if (limits.InstantStopSpeed < limits.BabystepSpeed)
            return new ArgumentException($"The instant-stop speed of stepper '{stepper.Name}' can't be below its babystep speed: a board that stops drops the babysteps it hasn't made yet at once.");

        if (stepper.BoardId < 0 || !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return new ArgumentException($"Board {stepper.BoardId} of stepper '{stepper.Name}' doesn't exist in machine '{machine.Name}'.");
        if (!machine.Entities.StepperDrivers.TryGetValue(driverId, out StepperDriver driver))
            return new ArgumentException($"Stepper driver {driverId} of stepper '{stepper.Name}' hasn't been added to machine '{machine.Name}'.");
        if (driver.BoardId != (uint)stepper.BoardId)
            return new ArgumentException($"Driver '{driver.Name}' of stepper '{stepper.Name}' is on board {driver.BoardId}, not on the stepper's board {stepper.BoardId}.");

        List<IStepper> driven = [.. DrivenSteppers(machine.Entities)];
        if (driven.FirstOrDefault(other => other.DriverId == driverId) is IStepper sharing)
            return new ArgumentException($"Driver '{driver.Name}' already drives stepper '{sharing.Name}'.");
        int used = driven.Count(other => other.BoardId == stepper.BoardId);
        if (used >= MAX_STEPPERS_PER_BOARD)
            return new ArgumentException($"Board '{board.Name}' already drives {MAX_STEPPERS_PER_BOARD} steppers, the most a board can.");
        if (driver.Tmc is Tmc2209 tmc && tmc.Registers(stepper.MicrostepsPerFullStep) is { IsError: true } registers)
            return new ArgumentException($"Stepper '{stepper.Name}': {registers.Exception!.Message}");

        IStepper added = stepper.WithBoardStepper((byte)used);
        IStepper? elsewhere = driven.FirstOrDefault(other => other.BoardId != stepper.BoardId);
        string? warning = elsewhere is null ? null :
            $"Stepper '{stepper.Name}' is on board '{board.Name}' but stepper '{elsewhere.Name}' is on board {elsewhere.BoardId}: " +
            "steppers on different boards move together only as well as clock sync keeps the boards together";
        return new StepperSetupResult(added, warning);
    }

    /// <summary>
    /// Checks a driver as it is added (or reconfigured) and resolves its pins: the step, direction and enable pins must
    /// be digital outputs, and every pin (a TMC2209's UART pins too) on the step pin's board and not live adjustable. A
    /// TMC2209's settings must be in range, and no other TMC2209 may use its address on the same UART.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="driver">The driver as given.</param>
    /// <returns>The driver with its pins as added, or why it can't be used.</returns>
    public static Result<StepperDriver> ResolveDriver(MachineStatePredicted machine, StepperDriver driver)
    {
        Result<Pin> step = AddPinCommand.FindAdded(machine, driver.Step);
        if (step.IsError)
            return step.Exception!;
        uint boardId = step.Value!.BoardId;
        if (!machine.Entities.Boards.ContainsKey(boardId))
            return new ArgumentException($"Board {boardId} of driver '{driver.Name}' doesn't exist in machine '{machine.Name}'.");

        Result<Pin> stepPin = FindPin(machine, driver, boardId, driver.Step, "step", requireOutput: true);
        if (stepPin.IsError)
            return stepPin.Exception!;
        Result<Pin> direction = FindPin(machine, driver, boardId, driver.Direction, "direction", requireOutput: true);
        if (direction.IsError)
            return direction.Exception!;
        Pin? enable = null;
        if (driver.Enable is not null)
        {
            Result<Pin> found = FindPin(machine, driver, boardId, driver.Enable, "enable", requireOutput: true);
            if (found.IsError)
                return found.Exception!;
            enable = found.Value;
        }

        Tmc2209? tmc = null;
        if (driver.Tmc is Tmc2209 settings)
        {
            Result valid = settings.Validate();
            if (valid.IsError)
                return new ArgumentException($"Driver '{driver.Name}': {valid.Exception.Message}");
            Result<Pin> tx = FindPin(machine, driver, boardId, settings.UartTx, "UART send", requireOutput: false);
            if (tx.IsError)
                return tx.Exception!;
            Result<Pin> rx = FindPin(machine, driver, boardId, settings.UartRx, "UART receive", requireOutput: false);
            if (rx.IsError)
                return rx.Exception!;
            foreach (StepperDriver other in machine.Entities.StepperDrivers.Values)
                if (other.Id != driver.Id && other.BoardId == boardId && other.Tmc is Tmc2209 otherTmc &&
                    otherTmc.UartTx.BoardsPinId == tx.Value!.BoardsPinId && otherTmc.Address == settings.Address)
                    return new ArgumentException(
                        $"Driver '{other.Name}' already uses TMC2209 address {settings.Address} on the UART of pin '{tx.Value!.Name}'.");
            tmc = settings with { UartTx = tx.Value!, UartRx = rx.Value! };
        }
        return driver.WithPins(stepPin.Value!, direction.Value!, enable, tmc);
    }

    /// <summary>
    /// Builds a stored stepper's board setup: for a TMC2209 driver, its <see cref="TmcMessages"/>; then
    /// <c>CONFIG_STEPPER</c>. The stop tail is separate (<see cref="StopTailMessages"/>), since it depends on every
    /// stepper of the machine.
    /// </summary>
    /// <param name="entities">The entities the stepper is stored in, with its board and driver.</param>
    /// <param name="stepper">The stepper as stored.</param>
    /// <returns>The messages, in sending order; none for a stepper without a <see cref="IStepper.BoardStepper"/>; or
    /// why they can't be built.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, IStepper stepper)
    {
        if (stepper.DriverId is not uint driverId || stepper.BoardStepper is not byte boardStepper)
            return Array.Empty<BoardMessage>();
        if (stepper.BoardId < 0 || !entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return new ArgumentException($"Board {stepper.BoardId} of stepper '{stepper.Name}' doesn't exist.");
        if (!entities.StepperDrivers.TryGetValue(driverId, out StepperDriver driver))
            return new ArgumentException($"Stepper driver {driverId} of stepper '{stepper.Name}' doesn't exist.");

        List<BoardMessage> messages = [];
        if (driver.Tmc is not null)
        {
            Result<BoardMessage[]> tmc = TmcMessages(entities, stepper);
            if (tmc.IsError)
                return tmc.Exception!;
            messages.AddRange(tmc.Value!);
        }

        StepperLimits limits = stepper.Limits;
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_STEPPER),
            boardStepper, driver.Step.BoardsPinId, driver.Direction.BoardsPinId, driver.Enable?.BoardsPinId ?? NO_PIN,
            driver.InvertDirection, driver.EnableHigh, Substeps(limits.InstantStopSpeed),
            Substeps(limits.BabystepSpeed), Substeps(limits.BabystepAcceleration));
        if (message.IsError)
            return message.Exception!;
        messages.Add(message.Value!);
        return messages.ToArray();
    }

    /// <summary>
    /// Builds a stored stepper's TMC2209 setup: <c>CONFIG_TMC_UART</c>, which ties its board stepper to the driver's
    /// UART (sending it again just reopens the UART), and a <c>TMC_WRITE</c> for each of the driver's
    /// <see cref="Tmc2209.Registers"/> at the stepper's microstepping.
    /// </summary>
    /// <param name="entities">The entities the stepper is stored in, with its board and driver.</param>
    /// <param name="stepper">The stepper as stored.</param>
    /// <returns>The messages; none unless the stepper is driven by a TMC2209; or why they can't be built.</returns>
    public static Result<BoardMessage[]> TmcMessages(Entities entities, IStepper stepper)
    {
        if (stepper.DriverId is not uint driverId || stepper.BoardStepper is not byte boardStepper ||
            !entities.StepperDrivers.TryGetValue(driverId, out StepperDriver driver) || driver.Tmc is not Tmc2209 tmc)
            return Array.Empty<BoardMessage>();
        if (stepper.BoardId < 0 || !entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return new ArgumentException($"Board {stepper.BoardId} of stepper '{stepper.Name}' doesn't exist.");

        Result<IReadOnlyList<TmcRegisterWrite>> registers = tmc.Registers(stepper.MicrostepsPerFullStep);
        if (registers.IsError)
            return new ArgumentException($"Stepper '{stepper.Name}': {registers.Exception!.Message}");
        List<BoardMessage> messages = [];
        Result<BoardMessage> uart = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_TMC_UART),
            boardStepper, tmc.UartTx.BoardsPinId, tmc.UartRx.BoardsPinId, tmc.Address, tmc.BaudRate);
        if (uart.IsError)
            return uart.Exception!;
        messages.Add(uart.Value!);
        foreach (TmcRegisterWrite write in registers.Value!)
        {
            Result<BoardMessage> written = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.TMC_WRITE),
                boardStepper, write.Register, write.Value);
            if (written.IsError)
                return written.Exception!;
            messages.Add(written.Value!);
        }
        return messages.ToArray();
    }

    /// <summary>
    /// Builds <c>CONFIG_STOP_TAIL</c> for every board with steppers, in order of board id: every board stops over the
    /// same tail, the longest <see cref="StepperLimits.StopTailSeconds"/> of the machine's driven steppers, so it is
    /// resent to all of them whenever a stepper joins.
    /// </summary>
    /// <param name="entities">The machine's entities.</param>
    /// <returns>The messages (none without driven steppers), or why one can't be built.</returns>
    public static Result<BoardMessage[]> StopTailMessages(Entities entities)
    {
        List<IStepper> driven = [.. DrivenSteppers(entities)];
        if (driven.Count == 0)
            return Array.Empty<BoardMessage>();
        Duration stopTail = Duration.FromSeconds(driven.Max(other => other.Limits.StopTailSeconds));
        List<BoardMessage> messages = [];
        foreach (int boardId in driven.Select(other => other.BoardId).Distinct().Order())
        {
            if (!entities.Boards.TryGetValue((uint)boardId, out Board? board))
                return new ArgumentException($"Board {boardId} of a stepper doesn't exist.");
            Result<BoardMessage> tail = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_STOP_TAIL), stopTail);
            if (tail.IsError)
                return tail.Exception!;
            messages.Add(tail.Value!);
        }
        return messages.ToArray();
    }

    /// <summary>
    /// How long a board takes to run a stepper's setup: its TMC2209's register writes, slower in proportion below
    /// <see cref="Tmc2209.DEFAULT_BAUD_RATE"/>.
    /// </summary>
    /// <param name="entities">The entities the stepper is stored in, with its driver.</param>
    /// <param name="stepper">The stepper as stored.</param>
    /// <returns>The expected duration; zero without a TMC2209.</returns>
    public static Duration ExpectedDuration(Entities entities, IStepper stepper)
    {
        if (stepper.BoardStepper is null || stepper.DriverId is not uint driverId ||
            !entities.StepperDrivers.TryGetValue(driverId, out StepperDriver driver) || driver.Tmc is not Tmc2209 tmc)
            return Duration.Zero;
        Result<IReadOnlyList<TmcRegisterWrite>> registers = tmc.Registers(stepper.MicrostepsPerFullStep);
        int writes = registers.IsSuccess ? registers.Value!.Count : 0;
        return TmcWriteDuration * (writes * (double)Tmc2209.DEFAULT_BAUD_RATE / tmc.BaudRate);
    }

    /// <summary>
    /// The machine's steppers that a board drives.
    /// </summary>
    /// <param name="entities">The machine's entities.</param>
    /// <returns>Each stepper with a <see cref="IStepper.BoardStepper"/>.</returns>
    public static IEnumerable<IStepper> DrivenSteppers(Entities entities) =>
        entities.ActuatorsLinear.Values.Cast<IActuator>()
            .Concat(entities.ActuatorsRotational.Values)
            .OfType<IStepper>()
            .Where(other => other.BoardStepper is not null);

    /// <summary>
    /// Converts a rate in microsteps to the substeps <c>CONFIG_STEPPER</c> sends.
    /// </summary>
    /// <param name="microsteps">Microsteps per second (or per second squared).</param>
    /// <returns>Substeps, rounded.</returns>
    private static ulong Substeps(double microsteps) =>
        (ulong)Math.Round(microsteps * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP);

    /// <summary>
    /// Finds a driver pin among the machine's pins and checks it is on the driver's board, that no live adjustment can
    /// change it and, optionally, that it is a digital output.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="driver">The driver.</param>
    /// <param name="boardId">The driver's board: its step pin's.</param>
    /// <param name="pin">The pin as given.</param>
    /// <param name="role">What the pin does, for messages.</param>
    /// <param name="requireOutput">True if it must be a digital output.</param>
    /// <returns>The pin as added, or why it can't be used.</returns>
    private static Result<Pin> FindPin(MachineStatePredicted machine, StepperDriver driver, uint boardId, Pin pin, string role, bool requireOutput)
    {
        Result<Pin> added = AddPinCommand.FindAdded(machine, pin);
        if (added.IsError)
            return added.Exception!;
        Pin found = added.Value!;
        if (found.BoardId != boardId)
            return new ArgumentException($"The {role} pin '{found.Name}' of driver '{driver.Name}' is on board {found.BoardId}, not on its step pin's board {boardId}.");
        if (requireOutput && (!found.IsOutput || !found.IsDigital))
            return new ArgumentException($"The {role} pin '{found.Name}' of driver '{driver.Name}' must be a digital output.");
        if (found.LiveAdjustable)
            return new ArgumentException($"Pin '{found.Name}' is live adjustable, so it can't be the {role} pin of driver '{driver.Name}'.");
        return found;
    }
}
