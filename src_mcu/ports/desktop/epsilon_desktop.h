#pragma once

/// @file
/// C API of the desktop port: the firmware core as a shared library that the C# tests (FakeBoard) load.
///
/// The library simulates up to EPSILON_DESKTOP_MAX_BOARDS boards, each with its own epsilon::Firmware, a clock that
/// only moves when the host calls epsilon_desktop_advance() (so tests are deterministic), fixed-size byte queues,
/// simulated pins and thermometers, and a log of the messages the board accepted. Boards are named by the handle
/// epsilon_desktop_create() returns. Not thread safe: call from one thread at a time (the C# side holds one lock).
/// The matching C# declarations are in src_host/EpsilonCore.Tests/Fakes/NativeBoard.cs.

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define EPSILON_DESKTOP_API __declspec(dllexport)
#else
#define EPSILON_DESKTOP_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/// Version of this C API. Changes whenever a function here changes, so the host can refuse a stale DLL.
#define EPSILON_DESKTOP_ABI_VERSION 11

/// The most boards that can exist at once.
#define EPSILON_DESKTOP_MAX_BOARDS 16

/// One message value in wire units, as epsilon::protocol::RawValue, but with TEXT and BYTES given as an offset
/// into a separate byte array so the struct can cross the C boundary.
typedef struct epsilon_raw_value
{
    /// Integer bits (two's complement if signed), float bits, 0/1, or a REPEAT's entry count.
    uint64_t bits;
    /// TEXT and BYTES: offset of the bytes in the accompanying byte array.
    uint32_t offset;
    /// TEXT and BYTES: number of bytes.
    uint32_t length;
} epsilon_raw_value;

/// @return EPSILON_DESKTOP_ABI_VERSION.
EPSILON_DESKTOP_API int32_t epsilon_desktop_abi_version(void);

/// @return The core's epsilon::FIRMWARE_VERSION.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_firmware_version(void);

/// Creates a simulated board. It does nothing until epsilon_desktop_start().
/// @param ticks_per_second The rate of the board's clock.
/// @return The board's handle, or -1 if EPSILON_DESKTOP_MAX_BOARDS already exist.
EPSILON_DESKTOP_API int32_t epsilon_desktop_create(uint32_t ticks_per_second);

/// Destroys a board, freeing its handle.
/// @param board The board's handle.
EPSILON_DESKTOP_API void epsilon_desktop_destroy(int32_t board);

/// Simulates a power-up: clears the clock, the byte queues and the message log, then runs hal::init() and setup().
/// Pins and thermometers keep their simulated values, and the saved settings (hal::save_settings()) are kept, as in
/// flash.
/// @param board The board's handle.
/// @param restart_id The value hal::random_u32() returns, which becomes the board's restart id.
EPSILON_DESKTOP_API void epsilon_desktop_start(int32_t board, uint32_t restart_id);

/// Moves the board's clock forward, then runs one poll() of its core.
/// @param board The board's handle.
/// @param ticks How many ticks to advance the clock by (0 just polls).
EPSILON_DESKTOP_API void epsilon_desktop_advance(int32_t board, uint64_t ticks);

/// @param board The board's handle.
/// @return The board's clock, in ticks.
EPSILON_DESKTOP_API uint64_t epsilon_desktop_ticks(int32_t board);

/// Passes bytes from the host to the board.
/// @param board The board's handle.
/// @param data The bytes.
/// @param length The number of bytes in @p data.
/// @return The number of bytes accepted; fewer than @p length if the board's receive queue is full.
EPSILON_DESKTOP_API size_t epsilon_desktop_send_to_board(int32_t board, const uint8_t* data, size_t length);

/// Takes bytes the board sent to the host.
/// @param board The board's handle.
/// @param buffer Where to put the bytes.
/// @param capacity The size of @p buffer.
/// @return The number of bytes written to @p buffer.
EPSILON_DESKTOP_API size_t epsilon_desktop_receive_from_board(int32_t board, uint8_t* buffer, size_t capacity);

// Test hooks: simulated hardware and a view of the core.

/// Sets a simulated digital input (such as an endstop), read by hal::read_digital().
/// @param board The board's handle.
/// @param pin The pin id.
/// @param level Nonzero for high.
EPSILON_DESKTOP_API void epsilon_desktop_set_pin(int32_t board, uint8_t pin, uint8_t level);

/// Reads a simulated output, driven by hal::write_digital().
/// @param board The board's handle.
/// @param pin The pin id.
/// @param changes If not null, receives how many times the output changed level since the board was created.
/// @return 1 if the core drives the pin high, 0 if low (or never driven).
EPSILON_DESKTOP_API uint8_t epsilon_desktop_pin_output(int32_t board, uint8_t pin, uint32_t* changes);

/// Sets a simulated thermometer: its pin reads (hal::read_analog()) what the thermistor set up on it with
/// CONFIG_THERMISTOR would read at this temperature. Thermometers start at 25 °C.
/// @param board The board's handle.
/// @param pin The thermometer's pin id.
/// @param millikelvin The temperature.
EPSILON_DESKTOP_API void epsilon_desktop_set_temperature(int32_t board, uint8_t pin, uint64_t millikelvin);

/// Puts a simulated TMC2209 on a driver UART's line: it answers on its address, keeps the registers written to it and
/// counts writes in IFCNT. A UART with no driver on an address gets no answer there. Drivers added before the core opens
/// the UART (with CONFIG_TMC_UART) wait on it.
/// @param board The board's handle.
/// @param tx_pin The UART's send pin.
/// @param address The driver's address, 0 to 3.
EPSILON_DESKTOP_API void epsilon_desktop_add_tmc_driver(int32_t board, uint8_t tx_pin, uint8_t address);

/// Reads a register of a simulated TMC2209 (epsilon_desktop_add_tmc_driver()).
/// @param board The board's handle.
/// @param tx_pin The UART's send pin.
/// @param address The driver's address, 0 to 3.
/// @param reg The register, 0 to 127.
/// @param value If not null, receives the last value written to it (0 if none).
/// @return How many times it was written; 0 if there is no such driver.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_tmc_register(int32_t board, uint8_t tx_pin, uint8_t address, uint8_t reg,
    uint32_t* value);

/// Holds queued commands in the buffer instead of starting them (epsilon::Firmware::hold_commands()).
/// @param board The board's handle.
/// @param hold Nonzero to hold them.
EPSILON_DESKTOP_API void epsilon_desktop_hold_commands(int32_t board, uint8_t hold);

/// Finishes the oldest buffered command at once (epsilon::Firmware::complete_next()).
/// @param board The board's handle.
/// @return 1 if a command was finished, 0 if not.
EPSILON_DESKTOP_API int32_t epsilon_desktop_complete_next(int32_t board);

/// @param board The board's handle.
/// @return The number of queued commands buffered and not started.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_buffered_count(int32_t board);

/// Stops the board as if something on it had (epsilon::Firmware::report_stop()).
/// @param board The board's handle.
/// @param state The RUN_STATE to report.
EPSILON_DESKTOP_API void epsilon_desktop_report_stop(int32_t board, uint8_t state);

/// Faults the board as if it had detected a problem (epsilon::Firmware::report_fault()).
/// @param board The board's handle.
/// @param code The FAULT code (see protocol.def).
/// @param entity What faulted.
/// @param detail A code-specific number, 0 if none.
EPSILON_DESKTOP_API void epsilon_desktop_report_fault(int32_t board, uint8_t code, uint32_t entity, int64_t detail);

/// Reads a stepper (epsilon::Firmware::stepper_position(), stepper_microstep() and stepper_babysteps()).
/// @param board The board's handle.
/// @param stepper The board's stepper (0 to 7).
/// @param enabled Receives 1 if its driver is set up and enabled, else 0; may be null.
/// @param microstep Receives the steps its curves made since it was set up (not counting babysteps); may be null.
/// @param babysteps Receives the babystep microsteps it made; may be null.
/// @return Where its curve has got to, in substeps (1/256 microstep) since CONFIG_STEPPER set it up.
EPSILON_DESKTOP_API int64_t epsilon_desktop_stepper_position(int32_t board, uint8_t stepper, uint8_t* enabled,
    int64_t* microstep, int64_t* babysteps);

/// One step the core made (hal::step()).
typedef struct epsilon_step
{
    /// The tick the step was due.
    uint64_t tick;
    /// The driver's step pin.
    uint8_t step_pin;
    /// The level of the direction pin for the step.
    uint8_t dir_high;
} epsilon_step;

/// Takes the steps the board made since the last call, oldest first.
/// @param board The board's handle.
/// @param steps Receives the steps.
/// @param capacity How many fit in steps; the rest wait for the next call.
/// @param lost Receives how many steps were dropped because the board's log was full; may be null.
/// @return The number of steps written.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_take_steps(int32_t board, epsilon_step* steps, uint32_t capacity, uint32_t* lost);

/// Puts a queued command (its timing prefix, then its message) straight into the board's buffer, as if it had
/// arrived over the link, so tests can run commands without a host. It is numbered like any other.
/// @param board The board's handle.
/// @param command The command's bytes.
/// @param length Their number.
/// @return 1 if it was buffered, 0 if it didn't fit or was invalid.
EPSILON_DESKTOP_API uint8_t epsilon_desktop_inject_queued(int32_t board, const uint8_t* command, size_t length);

/// Acts on an immediate message (its code, then its fields) as if it had arrived over the link, so tests can send
/// one without a host.
/// @param board The board's handle.
/// @param message The message's bytes.
/// @param length Their number.
EPSILON_DESKTOP_API void epsilon_desktop_inject_immediate(int32_t board, const uint8_t* message, size_t length);

/// Sets how far ahead of its tick the board wants each step (hal::step_lead_us()), as a port that times steps itself
/// does, so tests can check the core hands steps over early without changing when they are due. 0 (the default) hands
/// each step over once it is due.
/// @param board The board's handle.
/// @param microseconds The lead.
EPSILON_DESKTOP_API void epsilon_desktop_set_step_lead(int32_t board, uint32_t microseconds);

/// @param board The board's handle.
/// @return The board's RUN_STATE.
EPSILON_DESKTOP_API uint8_t epsilon_desktop_run_state(int32_t board);

/// @param board The board's handle.
/// @return The board's restart id.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_restart_id(int32_t board);

/// Reads the board's saved settings (what hal::save_settings() last wrote to its simulated flash, kept across
/// epsilon_desktop_start() and cleared by epsilon_desktop_create()).
/// @param board The board's handle.
/// @param buffer If not null, receives up to @p capacity bytes of them.
/// @param capacity The size of @p buffer.
/// @param length If not null, receives their length (0 if nothing was saved).
/// @return How many times they were saved since the board was created.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_saved_settings(int32_t board, uint8_t* buffer, size_t capacity, size_t* length);

/// @param board The board's handle.
/// @param pin The pin id.
/// @return 1 if a temperature controlled fan (CONFIG_TEMPERATURE_FAN, or saved) runs on the pin, else 0.
EPSILON_DESKTOP_API uint8_t epsilon_desktop_has_temperature_fan(int32_t board, uint8_t pin);

/// Takes the oldest message from the log of messages the board accepted (hal::trace_message()).
/// @param board The board's handle.
/// @param buffer Where to put the message's bytes (starting with its code; queued commands without their timing).
/// @param capacity The size of @p buffer.
/// @param queued Receives 1 for a queued command, 0 for an immediate one.
/// @return The message's length, 0 if the log is empty, or -1 if @p buffer is too small (the message is kept).
EPSILON_DESKTOP_API int32_t epsilon_desktop_take_received(int32_t board, uint8_t* buffer, size_t capacity,
    uint8_t* queued);

// Test hooks: the core's schema and framing, so the C# tests can check both sides agree.

/// @return The schema hash the core was built with (epsilon::protocol::schema_hash()).
EPSILON_DESKTOP_API uint32_t epsilon_desktop_schema_hash(void);

/// Encodes a message (or, if @p is_result, a command's COMMAND_RESULT data) with the core's encoder.
/// @param code The message code, or the command's code for result data.
/// @param is_result Nonzero to encode result data.
/// @param values The values in schema order.
/// @param count The number of values.
/// @param blob The bytes that TEXT and BYTES values point into (may be null if there are none).
/// @param out Where to write the bytes.
/// @param capacity The size of @p out.
/// @return The bytes written, or minus the epsilon::protocol::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_encode_message(uint8_t code, uint8_t is_result,
    const epsilon_raw_value* values, size_t count, const uint8_t* blob, uint8_t* out, size_t capacity);

/// Decodes a message (or, if @p is_result, a command's COMMAND_RESULT data) with the core's decoder.
/// @param bytes The bytes. TEXT and BYTES values are returned as offsets into them.
/// @param length The number of bytes.
/// @param is_result Nonzero to decode result data.
/// @param result_of For result data, the command's code; otherwise ignored.
/// @param code Receives the message code (for result data, @p result_of).
/// @param values Receives the values.
/// @param capacity The size of @p values.
/// @param count Receives the number of values.
/// @return The bytes read, or minus the epsilon::protocol::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_decode_message(const uint8_t* bytes, size_t length, uint8_t is_result,
    uint8_t result_of, uint8_t* code, epsilon_raw_value* values, size_t capacity, size_t* count);

/// @return The CRC-16/CCITT-FALSE of the bytes (epsilon::framing::crc16()).
EPSILON_DESKTOP_API uint16_t epsilon_desktop_crc16(const uint8_t* bytes, size_t length);

/// Encodes a frame with the core's framing (content, CRC, COBS, delimiter).
/// @return The bytes written, or minus the epsilon::framing::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_frame_encode(const uint8_t* content, size_t length, uint8_t* out,
    size_t capacity);

/// Decodes a frame (without its delimiter) with the core's framing.
/// @return The content length, or minus the epsilon::framing::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_frame_decode(const uint8_t* encoded, size_t length, uint8_t* out,
    size_t capacity);

#ifdef __cplusplus
}
#endif
