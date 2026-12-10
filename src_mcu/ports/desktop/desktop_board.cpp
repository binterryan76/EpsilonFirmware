/// @file
/// The desktop port: the Hal for simulated boards, and the C API that drives them (epsilon_desktop.h).
/// Every C API call selects its board as the current one, so the Hal functions (free functions, joined at link time)
/// act on that board.

#include "epsilon_desktop.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/firmware.hpp"
#include "epsilon/framing.hpp"
#include "epsilon/hal.hpp"
#include "epsilon/schema.hpp"

namespace
{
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
        std::array<std::uint64_t, 256> temperatures{}; ///< Simulated thermometers, in millikelvin.
        std::array<epsilon_step, 8192> steps{};        ///< Steps made and not taken yet (a ring).
        std::size_t steps_head = 0;
        std::size_t steps_count = 0;
        std::uint32_t steps_lost = 0;                  ///< Steps dropped because the ring was full.
    };

    /// Every board. Static, so the library uses no heap.
    std::array<DesktopBoard, EPSILON_DESKTOP_MAX_BOARDS> boards;

    /// The board the Hal functions act on.
    DesktopBoard* current = &boards[0];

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

    std::uint64_t read_temperature(std::uint8_t pin)
    {
        return current->temperatures[pin];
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
                boards[i].temperatures.fill(0);
                boards[i].to_board.clear();
                boards[i].to_host.clear();
                boards[i].received.clear();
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
