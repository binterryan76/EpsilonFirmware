/// @file
/// The desktop port: the Hal for simulated boards, and the C API that drives them (epsilon_desktop.h).
/// Every C API call selects its board as the current one, so the Hal functions (free functions, joined at link time)
/// act on that board.

#include "epsilon_desktop.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/firmware.hpp"
#include "epsilon/framing.hpp"
#include "epsilon/hal.hpp"
#include "epsilon/schema.hpp"
#include "epsilon/settings.hpp"
#include "epsilon/thermal.hpp"
#include "epsilon/tmc.hpp"

namespace
{
    /// What simulated thermometers read until a test sets them: 25 °C.
    constexpr std::uint64_t ROOM_TEMPERATURE_MILLIKELVIN = 298150;

    /// A fixed-size byte queue (first in, first out). No heap.
    /// @tparam Capacity The most bytes the queue holds.
    template <std::size_t Capacity>
    class ByteQueue
    {
    public:
        /// Empties the queue.
        void clear()
        {
            head_ = 0;
            count_ = 0;
        }

        /// @return The number of bytes in the queue.
        std::size_t size() const
        {
            return count_;
        }

        /// @return The number of bytes that can still be added.
        std::size_t space() const
        {
            return Capacity - count_;
        }

        /// Reads a byte without removing it.
        /// @param index Its position from the front.
        /// @return The byte.
        std::uint8_t peek(std::size_t index) const
        {
            return data_[(head_ + index) % Capacity];
        }

        /// Adds bytes to the back of the queue.
        /// @param bytes The bytes to add.
        /// @return The number of bytes added; fewer than requested once the queue is full.
        std::size_t push(std::span<const std::uint8_t> bytes)
        {
            std::size_t added = 0;
            while (added < bytes.size() && count_ < Capacity)
            {
                data_[(head_ + count_) % Capacity] = bytes[added];
                ++count_;
                ++added;
            }
            return added;
        }

        /// Removes bytes from the front of the queue.
        /// @param buffer Where to put the bytes.
        /// @return The number of bytes removed into the start of @p buffer.
        std::size_t pop(std::span<std::uint8_t> buffer)
        {
            std::size_t removed = 0;
            while (removed < buffer.size() && count_ > 0)
            {
                buffer[removed] = data_[head_];
                head_ = (head_ + 1) % Capacity;
                --count_;
                ++removed;
            }
            return removed;
        }

    private:
        std::array<std::uint8_t, Capacity> data_{};
        std::size_t head_ = 0;
        std::size_t count_ = 0;
    };

    /// A simulated TMC2209: its registers and write counter, answering on its address.
    struct SimulatedTmc
    {
        bool present = false;                       ///< A driver answers on this address.
        std::array<std::uint32_t, 128> registers{}; ///< The values written (IFCNT reads its own counter).
        std::array<std::uint32_t, 128> writes{};    ///< How many times each register was written.
        std::uint8_t write_count = 0;               ///< IFCNT: writes accepted, mod 256.
    };

    /// A simulated half-duplex driver UART and the drivers on its line. Every byte sent comes back (the echo), and a
    /// driver's reply follows a read request at once.
    struct TmcBus
    {
        bool used = false;                          ///< The bus exists (opened, or given drivers).
        bool open = false;                          ///< hal::driver_uart_open() opened it.
        std::uint8_t tx_pin = 0;                    ///< Its send pin, which names it.
        std::uint32_t baud_rate = 0;                ///< The rate it was opened at.
        std::array<SimulatedTmc, 4> drivers{};      ///< The drivers, by address.
        ByteQueue<256> received;                    ///< Bytes the core can read: echoes and replies.
        std::array<std::uint8_t, epsilon::tmc::LONG_DATAGRAM> datagram{}; ///< The datagram being received.
        std::size_t datagram_length = 0;
    };

    /// One simulated board.
    struct DesktopBoard
    {
        bool in_use = false;                       ///< The handle is taken.
        epsilon::Firmware firmware{};              ///< The board's core.
        std::uint64_t tick = 0;                    ///< The simulated clock.
        std::uint32_t ticks_per_second = 1'000'000; ///< The clock's rate.
        std::uint32_t random = 0;                  ///< What hal::random_u32() returns.
        std::uint32_t step_lead_us = 0;            ///< What hal::step_lead_us() returns.
        ByteQueue<8192> to_board;                  ///< Bytes from the host, waiting for the core.
        ByteQueue<8192> to_host;                   ///< Bytes from the core, waiting for the host.
        /// Accepted messages: each is [length][1 if queued][bytes...].
        ByteQueue<32768> received;
        std::array<std::uint8_t, 256> pins{};      ///< Simulated digital inputs.
        std::array<std::uint8_t, 256> outputs{};   ///< Levels the core drove its outputs to.
        std::array<std::uint32_t, 256> output_changes{}; ///< How many times each output changed level.
        std::array<std::uint64_t, 256> temperatures{}; ///< Simulated thermometers, in millikelvin (room temperature
                                                       ///< until set).
        std::array<epsilon_step, 8192> steps{};        ///< Steps made and not taken yet (a ring).
        std::size_t steps_head = 0;
        std::size_t steps_count = 0;
        std::uint32_t steps_lost = 0;                  ///< Steps dropped because the ring was full.
        std::array<TmcBus, 4> tmc_buses{};             ///< Simulated driver UARTs.
        std::array<std::uint8_t, epsilon::settings::MAX_BYTES> settings{}; ///< The simulated flash's saved settings,
                                                                         ///< kept across epsilon_desktop_start().
        std::size_t settings_length = 0;
        std::uint32_t settings_saves = 0;              ///< How many times hal::save_settings() wrote them.
    };

    /// Every board. Static, so the library uses no heap.
    std::array<DesktopBoard, EPSILON_DESKTOP_MAX_BOARDS> boards;

    /// The board the Hal functions act on.
    DesktopBoard* current = &boards[0];

    /// Finds the current board's driver UART with a send pin, optionally making it.
    /// @param tx_pin The send pin.
    /// @param create True to make the bus if it doesn't exist yet.
    /// @return The bus, or null if it doesn't exist (and can't be made: every bus is in use).
    TmcBus* find_bus(std::uint8_t tx_pin, bool create)
    {
        for (TmcBus& bus : current->tmc_buses)
        {
            if (bus.used && bus.tx_pin == tx_pin)
            {
                return &bus;
            }
        }
        if (!create)
        {
            return nullptr;
        }
        for (TmcBus& bus : current->tmc_buses)
        {
            if (!bus.used)
            {
                bus = TmcBus{};
                bus.used = true;
                bus.tx_pin = tx_pin;
                return &bus;
            }
        }
        return nullptr;
    }

    /// Runs a complete datagram on a bus's drivers: a write sets a register, a read request gets a reply. Datagrams
    /// with a bad CRC or for an address with no driver get no answer, as on a real line.
    /// @param bus The bus.
    void run_datagram(TmcBus& bus)
    {
        const std::span<const std::uint8_t> bytes(bus.datagram.data(), bus.datagram_length);
        if (bytes.back() != epsilon::tmc::crc8(bytes.first(bytes.size() - 1)) || bytes[1] >= bus.drivers.size())
        {
            return;
        }
        SimulatedTmc& driver = bus.drivers[bytes[1]];
        if (!driver.present)
        {
            return;
        }
        const std::uint8_t reg = bytes[2] & 0x7F;
        if (bytes.size() == epsilon::tmc::LONG_DATAGRAM)
        {
            driver.registers[reg] = (std::uint32_t{bytes[3]} << 24) | (std::uint32_t{bytes[4]} << 16) |
                (std::uint32_t{bytes[5]} << 8) | std::uint32_t{bytes[6]};
            ++driver.writes[reg];
            ++driver.write_count;
            return;
        }
        const std::uint32_t value = reg == epsilon::tmc::IFCNT ? driver.write_count : driver.registers[reg];
        std::array<std::uint8_t, epsilon::tmc::LONG_DATAGRAM> reply{epsilon::tmc::SYNC, epsilon::tmc::REPLY_ADDRESS, reg,
            static_cast<std::uint8_t>(value >> 24), static_cast<std::uint8_t>(value >> 16),
            static_cast<std::uint8_t>(value >> 8), static_cast<std::uint8_t>(value), 0};
        reply[7] = epsilon::tmc::crc8(std::span<const std::uint8_t>(reply.data(), 7));
        bus.received.push(reply);
    }

    /// Selects a board as the current one.
    /// @param handle The board's handle.
    /// @return The board, or null if the handle isn't in use.
    DesktopBoard* select(int32_t handle)
    {
        if (handle < 0 || handle >= EPSILON_DESKTOP_MAX_BOARDS || !boards[static_cast<std::size_t>(handle)].in_use)
        {
            return nullptr;
        }
        current = &boards[static_cast<std::size_t>(handle)];
        return current;
    }
}

namespace
{
    using epsilon::hal::PinInfo;
    using enum epsilon::hal::PinCapability;

    /// Capabilities of every simulated pin; GPIO26 to GPIO29 can also read analog values, like an RP2040.
    constexpr std::uint8_t DIGITAL = DIGITAL_INPUT | DIGITAL_OUTPUT | PWM;

    /// The simulated board's pins, named like an RP2040's.
    constexpr std::array<PinInfo, 30> PINS{{
        {"GPIO0", DIGITAL}, {"GPIO1", DIGITAL}, {"GPIO2", DIGITAL}, {"GPIO3", DIGITAL}, {"GPIO4", DIGITAL},
        {"GPIO5", DIGITAL}, {"GPIO6", DIGITAL}, {"GPIO7", DIGITAL}, {"GPIO8", DIGITAL}, {"GPIO9", DIGITAL},
        {"GPIO10", DIGITAL}, {"GPIO11", DIGITAL}, {"GPIO12", DIGITAL}, {"GPIO13", DIGITAL}, {"GPIO14", DIGITAL},
        {"GPIO15", DIGITAL}, {"GPIO16", DIGITAL}, {"GPIO17", DIGITAL}, {"GPIO18", DIGITAL}, {"GPIO19", DIGITAL},
        {"GPIO20", DIGITAL}, {"GPIO21", DIGITAL}, {"GPIO22", DIGITAL}, {"GPIO23", DIGITAL}, {"GPIO24", DIGITAL},
        {"GPIO25", DIGITAL}, {"GPIO26", DIGITAL | ANALOG_INPUT}, {"GPIO27", DIGITAL | ANALOG_INPUT},
        {"GPIO28", DIGITAL | ANALOG_INPUT}, {"GPIO29", DIGITAL | ANALOG_INPUT},
    }};
}

namespace epsilon::hal
{
    void init()
    {
    }

    const char* board_name()
    {
        return "Epsilon Desktop";
    }

    std::size_t unique_id(std::span<std::uint8_t> buffer)
    {
        // "DESK" and the board's handle, so simulated boards differ.
        const auto handle = static_cast<std::uint8_t>(current - boards.data());
        const std::array<std::uint8_t, 8> id{'D', 'E', 'S', 'K', 0, 0, 0, handle};
        const std::size_t count = buffer.size() < id.size() ? buffer.size() : id.size();
        for (std::size_t i = 0; i < count; ++i)
        {
            buffer[i] = id[i];
        }
        return count;
    }

    std::span<const PinInfo> pins()
    {
        return PINS;
    }

    std::uint64_t ticks()
    {
        return current->tick;
    }

    std::uint32_t ticks_per_second()
    {
        return current->ticks_per_second;
    }

    std::size_t read_from_host(std::span<std::uint8_t> buffer)
    {
        return current->to_board.pop(buffer);
    }

    std::size_t write_to_host(std::span<const std::uint8_t> bytes)
    {
        return current->to_host.push(bytes);
    }

    std::uint32_t random_u32()
    {
        return current->random;
    }

    bool read_digital(std::uint8_t pin)
    {
        return current->pins[pin] != 0;
    }

    void write_digital(std::uint8_t pin, bool high)
    {
        const std::uint8_t level = high ? 1 : 0;
        if (current->outputs[pin] != level)
        {
            current->outputs[pin] = level;
            ++current->output_changes[pin];
        }
    }

    void step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick)
    {
        write_digital(dir_pin, dir_high);
        if (current->steps_count == current->steps.size())
        {
            ++current->steps_lost;
            return;
        }
        current->steps[(current->steps_head + current->steps_count) % current->steps.size()] =
            epsilon_step{tick, step_pin, static_cast<std::uint8_t>(dir_high ? 1 : 0)};
        ++current->steps_count;
    }

    std::uint32_t step_lead_us()
    {
        return current->step_lead_us;
    }

    bool driver_uart_open(std::uint8_t tx_pin, std::uint8_t rx_pin, std::uint32_t baud_rate)
    {
        // Any two of the board's pins will do (a pin can also be both, as for a one-wire software UART).
        if (tx_pin >= PINS.size() || rx_pin >= PINS.size() || baud_rate == 0)
        {
            return false;
        }
        TmcBus* bus = find_bus(tx_pin, true);
        if (bus == nullptr)
        {
            return false;
        }
        bus->open = true;
        bus->baud_rate = baud_rate;
        return true;
    }

    std::size_t driver_uart_write(std::uint8_t tx_pin, std::span<const std::uint8_t> bytes)
    {
        TmcBus* bus = find_bus(tx_pin, false);
        if (bus == nullptr || !bus->open)
        {
            return 0;
        }
        for (const std::uint8_t byte : bytes)
        {
            bus->received.push(std::span<const std::uint8_t>(&byte, 1));
            // A datagram starts with the sync byte; anything else between datagrams is noise.
            if (bus->datagram_length == 0 && (byte & 0x0F) != epsilon::tmc::SYNC)
            {
                continue;
            }
            bus->datagram[bus->datagram_length++] = byte;
            const bool write = bus->datagram_length >= 3 && (bus->datagram[2] & 0x80) != 0;
            const std::size_t length = write ? epsilon::tmc::LONG_DATAGRAM : epsilon::tmc::SHORT_DATAGRAM;
            if (bus->datagram_length == length)
            {
                run_datagram(*bus);
                bus->datagram_length = 0;
            }
        }
        return bytes.size();
    }

    std::size_t driver_uart_read(std::uint8_t tx_pin, std::span<std::uint8_t> buffer)
    {
        TmcBus* bus = find_bus(tx_pin, false);
        return bus == nullptr ? 0 : bus->received.pop(buffer);
    }

    std::uint16_t read_analog(std::uint8_t pin)
    {
        // A simulated thermometer reads what its thermistor (CONFIG_THERMISTOR) would at the simulated temperature;
        // without one, the pin reads as an open circuit.
        const epsilon::thermal::Thermistor* thermistor = current->firmware.thermistor(pin);
        if (thermistor == nullptr)
        {
            return 0xFFFF;
        }
        const double fraction = epsilon::thermal::fraction(*thermistor, static_cast<double>(current->temperatures[pin]) / 1000.0);
        return static_cast<std::uint16_t>(std::lround(std::clamp(fraction, 0.0, 1.0) * 65535.0));
    }

    std::size_t load_settings(std::span<std::uint8_t> buffer)
    {
        const std::size_t count = std::min(buffer.size(), current->settings_length);
        std::copy_n(current->settings.begin(), count, buffer.begin());
        return count;
    }

    bool save_settings(std::span<const std::uint8_t> bytes)
    {
        if (bytes.size() > current->settings.size())
        {
            return false;
        }
        std::copy(bytes.begin(), bytes.end(), current->settings.begin());
        current->settings_length = bytes.size();
        ++current->settings_saves;
        return true;
    }

    void trace_message(std::span<const std::uint8_t> message, bool queued)
    {
        // Messages that don't fit are dropped from the log; the core is unaffected.
        if (message.size() > 255 || current->received.space() < message.size() + 2)
        {
            return;
        }
        const std::array<std::uint8_t, 2> header{static_cast<std::uint8_t>(message.size()), static_cast<std::uint8_t>(queued ? 1 : 0)};
        current->received.push(header);
        current->received.push(message);
    }
}

extern "C"
{
    int32_t epsilon_desktop_abi_version(void)
    {
        return EPSILON_DESKTOP_ABI_VERSION;
    }

    uint32_t epsilon_desktop_firmware_version(void)
    {
        return epsilon::FIRMWARE_VERSION;
    }

    int32_t epsilon_desktop_create(uint32_t ticks_per_second)
    {
        for (std::size_t i = 0; i < boards.size(); ++i)
        {
            if (!boards[i].in_use)
            {
                boards[i].in_use = true;
                boards[i].ticks_per_second = ticks_per_second > 0 ? ticks_per_second : 1'000'000;
                boards[i].tick = 0;
                boards[i].step_lead_us = 0;
                boards[i].pins.fill(0);
                boards[i].outputs.fill(0);
                boards[i].output_changes.fill(0);
                boards[i].temperatures.fill(ROOM_TEMPERATURE_MILLIKELVIN);
                boards[i].to_board.clear();
                boards[i].to_host.clear();
                boards[i].received.clear();
                boards[i].tmc_buses.fill(TmcBus{});
                boards[i].settings_length = 0;
                boards[i].settings_saves = 0;
                return static_cast<int32_t>(i);
            }
        }
        return -1;
    }

    void epsilon_desktop_destroy(int32_t board)
    {
        if (select(board) != nullptr)
        {
            current->in_use = false;
        }
    }

    void epsilon_desktop_start(int32_t board, uint32_t restart_id)
    {
        if (select(board) == nullptr)
        {
            return;
        }
        current->tick = 0;
        current->random = restart_id;
        current->to_board.clear();
        current->to_host.clear();
        current->received.clear();
        current->steps_head = 0;
        current->steps_count = 0;
        current->steps_lost = 0;
        epsilon::hal::init();
        current->firmware.setup();
    }

    void epsilon_desktop_advance(int32_t board, uint64_t ticks)
    {
        if (select(board) == nullptr)
        {
            return;
        }
        current->tick += ticks;
        current->firmware.poll();
    }

    uint64_t epsilon_desktop_ticks(int32_t board)
    {
        return select(board) != nullptr ? current->tick : 0;
    }

    size_t epsilon_desktop_send_to_board(int32_t board, const uint8_t* data, size_t length)
    {
        if (select(board) == nullptr || data == nullptr)
        {
            return 0;
        }
        return current->to_board.push(std::span<const std::uint8_t>(data, length));
    }

    size_t epsilon_desktop_receive_from_board(int32_t board, uint8_t* buffer, size_t capacity)
    {
        if (select(board) == nullptr || buffer == nullptr)
        {
            return 0;
        }
        return current->to_host.pop(std::span<std::uint8_t>(buffer, capacity));
    }

    void epsilon_desktop_set_pin(int32_t board, uint8_t pin, uint8_t level)
    {
        if (select(board) != nullptr)
        {
            current->pins[pin] = level != 0 ? 1 : 0;
        }
    }

    uint8_t epsilon_desktop_pin_output(int32_t board, uint8_t pin, uint32_t* changes)
    {
        if (select(board) == nullptr)
        {
            return 0;
        }
        if (changes != nullptr)
        {
            *changes = current->output_changes[pin];
        }
        return current->outputs[pin];
    }

    void epsilon_desktop_set_temperature(int32_t board, uint8_t pin, uint64_t millikelvin)
    {
        if (select(board) != nullptr)
        {
            current->temperatures[pin] = millikelvin;
        }
    }

    void epsilon_desktop_add_tmc_driver(int32_t board, uint8_t tx_pin, uint8_t address)
    {
        if (select(board) == nullptr || address >= 4)
        {
            return;
        }
        if (TmcBus* bus = find_bus(tx_pin, true); bus != nullptr)
        {
            bus->drivers[address].present = true;
        }
    }

    uint32_t epsilon_desktop_tmc_register(int32_t board, uint8_t tx_pin, uint8_t address, uint8_t reg, uint32_t* value)
    {
        if (select(board) == nullptr || address >= 4 || reg >= 128)
        {
            return 0;
        }
        const TmcBus* bus = find_bus(tx_pin, false);
        if (bus == nullptr)
        {
            return 0;
        }
        const SimulatedTmc& driver = bus->drivers[address];
        if (value != nullptr)
        {
            *value = driver.registers[reg];
        }
        return driver.writes[reg];
    }

    void epsilon_desktop_hold_commands(int32_t board, uint8_t hold)
    {
        if (select(board) != nullptr)
        {
            current->firmware.hold_commands(hold != 0);
        }
    }

    int32_t epsilon_desktop_complete_next(int32_t board)
    {
        return select(board) != nullptr && current->firmware.complete_next() ? 1 : 0;
    }

    uint32_t epsilon_desktop_buffered_count(int32_t board)
    {
        return select(board) != nullptr ? static_cast<uint32_t>(current->firmware.buffered_count()) : 0;
    }

    void epsilon_desktop_report_stop(int32_t board, uint8_t state)
    {
        if (select(board) != nullptr)
        {
            current->firmware.report_stop(static_cast<epsilon::protocol::RUN_STATE>(state));
        }
    }

    void epsilon_desktop_report_fault(int32_t board, uint8_t code, uint32_t entity, int64_t detail)
    {
        if (select(board) != nullptr)
        {
            current->firmware.report_fault(static_cast<epsilon::protocol::FAULT>(code), entity, detail);
        }
    }

    int64_t epsilon_desktop_stepper_position(int32_t board, uint8_t stepper, uint8_t* enabled, int64_t* microstep,
        int64_t* babysteps)
    {
        if (select(board) == nullptr)
        {
            return 0;
        }
        if (enabled != nullptr)
        {
            *enabled = current->firmware.stepper_enabled(stepper) ? 1 : 0;
        }
        if (microstep != nullptr)
        {
            *microstep = current->firmware.stepper_microstep(stepper);
        }
        if (babysteps != nullptr)
        {
            *babysteps = current->firmware.stepper_babysteps(stepper);
        }
        return current->firmware.stepper_position(stepper);
    }

    uint32_t epsilon_desktop_take_steps(int32_t board, epsilon_step* steps, uint32_t capacity, uint32_t* lost)
    {
        if (select(board) == nullptr)
        {
            return 0;
        }
        if (lost != nullptr)
        {
            *lost = current->steps_lost;
        }
        current->steps_lost = 0;
        uint32_t taken = 0;
        while (taken < capacity && current->steps_count > 0 && steps != nullptr)
        {
            steps[taken++] = current->steps[current->steps_head];
            current->steps_head = (current->steps_head + 1) % current->steps.size();
            --current->steps_count;
        }
        return taken;
    }

    uint8_t epsilon_desktop_inject_queued(int32_t board, const uint8_t* command, size_t length)
    {
        if (select(board) == nullptr || command == nullptr)
        {
            return 0;
        }
        return current->firmware.inject_queued(std::span<const std::uint8_t>(command, length)) ? 1 : 0;
    }

    void epsilon_desktop_inject_immediate(int32_t board, const uint8_t* message, size_t length)
    {
        if (select(board) != nullptr && message != nullptr)
        {
            current->firmware.inject_immediate(std::span<const std::uint8_t>(message, length));
        }
    }

    void epsilon_desktop_set_step_lead(int32_t board, uint32_t microseconds)
    {
        if (select(board) != nullptr)
        {
            current->step_lead_us = microseconds;
        }
    }

    uint8_t epsilon_desktop_run_state(int32_t board)
    {
        return select(board) != nullptr ? static_cast<uint8_t>(current->firmware.run_state()) : 0;
    }

    uint32_t epsilon_desktop_restart_id(int32_t board)
    {
        return select(board) != nullptr ? current->firmware.restart_id() : 0;
    }

    uint32_t epsilon_desktop_saved_settings(int32_t board, uint8_t* buffer, size_t capacity, size_t* length)
    {
        if (select(board) == nullptr)
        {
            if (length != nullptr)
            {
                *length = 0;
            }
            return 0;
        }
        if (length != nullptr)
        {
            *length = current->settings_length;
        }
        if (buffer != nullptr)
        {
            std::copy_n(current->settings.begin(), std::min(capacity, current->settings_length), buffer);
        }
        return current->settings_saves;
    }

    uint8_t epsilon_desktop_has_temperature_fan(int32_t board, uint8_t pin)
    {
        return select(board) != nullptr && current->firmware.has_temperature_fan(pin) ? 1 : 0;
    }

    int32_t epsilon_desktop_take_received(int32_t board, uint8_t* buffer, size_t capacity, uint8_t* queued)
    {
        if (select(board) == nullptr || buffer == nullptr || queued == nullptr || current->received.size() < 2)
        {
            return 0;
        }
        const std::size_t length = current->received.peek(0);
        if (length > capacity)
        {
            return -1;
        }
        std::array<std::uint8_t, 2> header{};
        current->received.pop(header);
        *queued = header[1];
        return static_cast<int32_t>(current->received.pop(std::span<std::uint8_t>(buffer, length)));
    }

    uint32_t epsilon_desktop_schema_hash(void)
    {
        return epsilon::protocol::schema_hash();
    }

    int32_t epsilon_desktop_encode_message(uint8_t code, uint8_t is_result, const epsilon_raw_value* values,
        size_t count, const uint8_t* blob, uint8_t* out, size_t capacity)
    {
        using namespace epsilon::protocol;
        if (count > MAX_VALUES || (count > 0 && values == nullptr) || out == nullptr)
        {
            return -static_cast<int32_t>(Error::WrongValueCount);
        }
        std::array<RawValue, MAX_VALUES> raw{};
        for (size_t i = 0; i < count; ++i)
        {
            raw[i].bits = values[i].bits;
            raw[i].length = values[i].length;
            raw[i].data = blob != nullptr ? blob + values[i].offset : nullptr;
        }
        std::span<const RawValue> span(raw.data(), count);
        std::span<std::uint8_t> output(out, capacity);
        CodecResult result = is_result != 0
            ? encode_result(static_cast<MessageCode>(code), span, output)
            : encode(static_cast<MessageCode>(code), span, output);
        return result.error == Error::None ? static_cast<int32_t>(result.length) : -static_cast<int32_t>(result.error);
    }

    int32_t epsilon_desktop_decode_message(const uint8_t* bytes, size_t length, uint8_t is_result, uint8_t result_of,
        uint8_t* code, epsilon_raw_value* values, size_t capacity, size_t* count)
    {
        using namespace epsilon::protocol;
        if (bytes == nullptr || code == nullptr || values == nullptr || count == nullptr)
        {
            return -static_cast<int32_t>(Error::Truncated);
        }
        Message message{};
        std::span<const std::uint8_t> input(bytes, length);
        CodecResult result = is_result != 0
            ? decode_result(static_cast<MessageCode>(result_of), input, message)
            : decode(input, message);
        if (result.error != Error::None)
        {
            return -static_cast<int32_t>(result.error);
        }
        if (message.value_count > capacity)
        {
            return -static_cast<int32_t>(Error::TooManyValues);
        }
        *code = message.definition->code;
        *count = message.value_count;
        for (size_t i = 0; i < message.value_count; ++i)
        {
            const RawValue& value = message.values[i];
            values[i].bits = value.bits;
            values[i].length = static_cast<uint32_t>(value.length);
            values[i].offset = value.data != nullptr ? static_cast<uint32_t>(value.data - bytes) : 0;
        }
        return static_cast<int32_t>(result.length);
    }

    uint16_t epsilon_desktop_crc16(const uint8_t* bytes, size_t length)
    {
        return epsilon::framing::crc16(std::span<const std::uint8_t>(bytes, bytes != nullptr ? length : 0));
    }

    int32_t epsilon_desktop_frame_encode(const uint8_t* content, size_t length, uint8_t* out, size_t capacity)
    {
        using namespace epsilon::framing;
        if (content == nullptr || out == nullptr)
        {
            return -static_cast<int32_t>(Error::BufferTooSmall);
        }
        FramingResult result = encode(std::span<const std::uint8_t>(content, length), std::span<std::uint8_t>(out, capacity));
        return result.error == Error::None ? static_cast<int32_t>(result.length) : -static_cast<int32_t>(result.error);
    }

    int32_t epsilon_desktop_frame_decode(const uint8_t* encoded, size_t length, uint8_t* out, size_t capacity)
    {
        using namespace epsilon::framing;
        if (encoded == nullptr || out == nullptr)
        {
            return -static_cast<int32_t>(Error::Empty);
        }
        FramingResult result = decode(std::span<const std::uint8_t>(encoded, length), std::span<std::uint8_t>(out, capacity));
        return result.error == Error::None ? static_cast<int32_t>(result.length) : -static_cast<int32_t>(result.error);
    }
}
