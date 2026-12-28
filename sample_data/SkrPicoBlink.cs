// The stage 3 hardware check: a BTT SKR Pico running epsilon_rp2040.uf2 connects over USB, identifies itself, syncs
// its clock and blinks a pin. Run it from EpsilonDesktop with "Send code file" (or set it as the startup script).
//
// Before running it:
// 1. Flash the board: hold BOOTSEL (or set the BOOT jumper) while plugging in USB, then copy
//    src_mcu/build/rp2040/ports/rp2040/epsilon_rp2040.uf2 to the RPI-RP2 drive that appears.
// 2. Find its COM port in Device Manager ("USB Serial Device") and set PORT_NAME below.
// 3. Plug a fan, or an LED with a resistor, into the connector of BLINK_PIN_NAME (GPIO17 is FAN1 on the SKR Pico; the
//    fan connectors switch their ground through a MOSFET, so the board needs its 12/24 V supply for the fan to run).
//    Never blink a heater pin (GPIO21 bed, GPIO23 hotend).
//
// To flash a new build later without the button, open the port at 1200 baud (the board reboots into BOOTSEL).

using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Communication;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Units;
using GenericHelpers;
using System;
using System.Threading.Tasks;
using UnitsNet;

const string PORT_NAME = "COM5";
const string BLINK_PIN_NAME = "GPIO17";

MotionSystemPrecisions precisions = new(
    Length.FromMillimeters(0.0001),
    Angle.FromDegrees(0.001),
    Duration.FromMicroseconds(10));

Machine picoMachine = new(
    "SKR Pico",
    DisplayUnits.DefaultMetric,
    Logger,
    precisions);

// How the host reaches the board: its USB serial port, at a baud rate USB CDC ignores (but not 1200, which reboots the
// board into its bootloader). A UsbSerialDefinition with the board's serial number (its unique id, logged when it is
// identified) would find it even if Windows gives it another COM port.
CommunicatorDefinition picoCommunicator = new SerialPortDefinition(0, "SKR Pico USB", PORT_NAME);

// Builds the machine from an empty state; the engine runs it again to rebuild the machine after a fault that needs it.
async Task<Result> InitializePicoMachine(EpsilonEngine engine, uint machineId)
{
    Result<BoardIdentity> identity = await engine.ConnectBoardAsync(machineId, picoCommunicator);
    if (identity.IsError)
        return identity.Exception!;

    BoardIdentity board = identity.Value!;
    Logger.Log(
        $"Identified '{board.BoardName}': firmware {board.FirmwareVersion}, clock {board.ClockFrequency}, " +
        $"buffer {board.CommandBufferBytes} bytes, {board.Pins.Count} pins, id {Convert.ToHexString(board.UniqueId.AsSpan())}.");

    engine.EnqueueCommands(machineId,
    [
        new AddCommunicatorDefinitionCommand(picoCommunicator),
        new AddBoardCommand(new Board("SKR Pico", picoCommunicator.Id, board)),
        new AddPinCommand(new Pin(BLINK_PIN_NAME, "Blink", boardId: 0, isOutput: true, isDigital: true)),
    ]);
    return await engine.WhenAllCommandsComplete(machineId);
}

// The machine's id is assigned when it is added; the initialization routine connects to the board.
Engine.AddMachineQueue(picoMachine, InitializePicoMachine);
Result initialized = await InitializePicoMachine(Engine, picoMachine.Id);
if (initialized.IsError)
    throw initialized.Exception!;

// Wait for the clock sync to be measured (it needs 2 s of samples; the log says when), so the blinks are scheduled on
// the board's clock, then blink: 5 slow blinks, then 20 fast ones right after them.
await Task.Delay(3000);
uint blinkPinId = 0;
Engine.EnqueueCommands(picoMachine.Id,
[
    new BlinkPinCommand(blinkPinId, 5, Duration.FromMilliseconds(500), Duration.FromMilliseconds(500)),
    new BlinkPinCommand(blinkPinId, 20, Duration.FromMilliseconds(50), Duration.FromMilliseconds(50)),
]);
Result blinked = await Engine.WhenAllCommandsComplete(picoMachine.Id);
Logger.Log(blinked.IsSuccess ? "Blinks finished." : $"Blinks failed: {blinked.Exception!.Message}");
