#pragma once

/// @file
/// The hardware abstraction layer (Hal): everything the core needs from a board.
///
/// The core only declares these functions. Each port (ports/rp2040, ports/desktop, ...) defines them, and the
/// linker joins the two, so a call into the Hal costs no more than any other function call. A port must define
/// every function here, otherwise linking fails.
///
/// Rules for every Hal function: no heap allocation after epsilon::hal::init(), no exceptions, never block (except
/// epsilon::hal::save_settings()).

#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::hal
{
    /// What a pin can do, as bit flags. Reported to the host in PIN_LIST; the host's PinCapabilities matches them.
    enum PinCapability : std::uint8_t
    {
        DIGITAL_INPUT = 0x01,  ///< Can be read as high or low (endstops, switches).
        DIGITAL_OUTPUT = 0x02, ///< Can be driven high or low (step, direction, enable, fans).
        PWM = 0x04,            ///< Can output a duty cycle (heaters, fans, lights).
        ANALOG_INPUT = 0x08,   ///< Can be read by the ADC (thermistors).
    };

    /// One of the board's pins. Its index in pins() is the pin id the protocol uses.
    struct PinInfo
    {
        const char* name;          ///< The name the host's scripts use, as printed on the MCU's datasheet (GPIO5, PA3).
        std::uint8_t capabilities; ///< PinCapability flags.
    };

    /// Prepares the hardware (clocks, timers, the host connection). Called once, before epsilon::setup().
    void init();

    /// The board clock: ticks since the board started. Monotonic, 64 bits so it never wraps in practice.
    /// @return The current tick.
    std::uint64_t ticks();

    /// The rate of epsilon::hal::ticks().
    /// @return Ticks per second.
    std::uint32_t ticks_per_second();

    /// Reads bytes received from the host, without blocking.
    /// @param buffer Where to put the bytes.
    /// @return The number of bytes written to the start of @p buffer; 0 if nothing has arrived.
    std::size_t read_from_host(std::span<std::uint8_t> buffer);

    /// Queues bytes to send to the host, without blocking.
    /// @param bytes The bytes to send.
    /// @return The number of bytes accepted from the start of @p bytes; fewer than requested if the transmit
    /// buffer is full.
    std::size_t write_to_host(std::span<const std::uint8_t> bytes);

    /// A random number, used for the restart id that tells the host the board rebooted. Called once in setup(), so it
    /// should differ between power-ups (for example from a hardware random source or uninitialized RAM).
    /// @return The number.
    std::uint32_t random_u32();

    /// The board's name, reported in IDENTIFY_RESPONSE.
    /// @return A short name (at most 16 bytes; longer names are cut), such as "BTT SKR Pico".
    const char* board_name();

    /// The MCU's unique id (for example its flash chip's id), reported in IDENTIFY_RESPONSE so the host can tell
    /// boards apart.
    /// @param buffer Where to put the id.
    /// @return The number of bytes written (at most 8 are sent).
    std::size_t unique_id(std::span<std::uint8_t> buffer);

    /// The board's pins, indexed by pin id. Fixed for a given firmware build and board.
    /// @return The pins (at most 255).
    std::span<const PinInfo> pins();

    /// Reads a digital input, such as an endstop.
    /// @param pin The board's pin id.
    /// @return True if the pin reads high.
    bool read_digital(std::uint8_t pin);

    /// Drives a digital output, such as the pin BLINK_PIN toggles. The port sets the pin up as an output the first
    /// time it is written.
    /// @param pin The board's pin id.
    /// @param high True to drive the pin high, false to drive it low.
    void write_digital(std::uint8_t pin, bool high);

    /// Makes one step on a step/direction driver at a tick: sets the direction pin, then pulses the step pin. The core
    /// calls it up to step_lead_us() before the step's tick (or a little after it, if a poll was late), in tick order for
    /// each stepper; a step handed over is counted as made.
    /// @param step_pin The driver's step pin.
    /// @param dir_pin The driver's direction pin.
    /// @param dir_high The level the direction pin needs for this step.
    /// @param tick The tick the step is due (a simulated board records it; a real one times the step to it).
    void step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick);

    /// @return How far ahead of its tick, in microseconds, the port wants each step: 0 to be given each step once it is
    /// due, more for a port that times steps itself (such as with PIO). The core also starts each MOVE this early, so
    /// the steps of back to back MOVEs are on time.
    std::uint32_t step_lead_us();

    /// Opens a UART for talking to stepper drivers (such as TMC2209s on a shared PDN_UART line), 8 data bits, no
    /// parity, 1 stop bit. Opening one that is already open at the same rate does nothing.
    /// @param tx_pin The pin it sends on; it also names the UART in driver_uart_write() and driver_uart_read().
    /// @param rx_pin The pin it receives on.
    /// @param baud_rate Bits per second.
    /// @return False if the board can't use these pins as a UART.
    bool driver_uart_open(std::uint8_t tx_pin, std::uint8_t rx_pin, std::uint32_t baud_rate);

    /// Queues bytes to send on a driver UART, without blocking.
    /// @param tx_pin The UART's send pin, as passed to driver_uart_open().
    /// @param bytes The bytes.
    /// @return The number of bytes accepted from the start of @p bytes; fewer if its transmit buffer is full.
    std::size_t driver_uart_write(std::uint8_t tx_pin, std::span<const std::uint8_t> bytes);

    /// Reads bytes a driver UART received, without blocking. On a half-duplex line these include the bytes it sent.
    /// @param tx_pin The UART's send pin, as passed to driver_uart_open().
    /// @param buffer Where to put the bytes.
    /// @return The number of bytes written to the start of @p buffer; 0 if nothing has arrived.
    std::size_t driver_uart_read(std::uint8_t tx_pin, std::span<std::uint8_t> buffer);

    /// Reads an analog input, such as a thermistor's voltage divider. The port sets the pin up for its ADC the first
    /// time it is read. The core only reads pins whose PinInfo has ANALOG_INPUT.
    /// @param pin The board's pin id.
    /// @return The voltage as a fraction of the ADC's reference: 0 (ground) to 65535 (the reference).
    std::uint16_t read_analog(std::uint8_t pin);

    /// Reads the settings last saved with save_settings(), which survive power cycles (the board's flash). The core
    /// checks them, so a port may return whatever its storage holds (such as an erased flash sector).
    /// @param buffer Where to put the bytes (settings::MAX_BYTES).
    /// @return The number of bytes written to the start of @p buffer; 0 if nothing was ever saved.
    std::size_t load_settings(std::span<std::uint8_t> buffer);

    /// Saves settings so load_settings() returns them after a power cycle, replacing what was saved. The one Hal
    /// function that may block: writing flash can take tens of milliseconds, so the core only calls it with the steppers
    /// at rest, and only when the settings changed.
    /// @param bytes The settings (at most settings::MAX_BYTES).
    /// @return False if they couldn't be saved.
    bool save_settings(std::span<const std::uint8_t> bytes);

    /// Called with every message the core accepts from the host (after the link and decoding), so a test port can
    /// record them. Real boards do nothing.
    /// @param message The message's bytes, starting with its code (for a queued command, without its timing).
    /// @param queued True for a queued command, false for an immediate one.
    void trace_message(std::span<const std::uint8_t> message, bool queued);
}
