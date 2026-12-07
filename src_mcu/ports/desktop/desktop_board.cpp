/// @file
/// The desktop port: the Hal for a simulated board, and the C API that drives it (epsilon_desktop.h).

#include "epsilon_desktop.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

#include "epsilon/firmware.hpp"
#include "epsilon/hal.hpp"

namespace
{
    /// The simulated clock runs at the RP2040's timer rate, so tick values look like a real board's.
    constexpr std::uint32_t TICKS_PER_SECOND = 1'000'000;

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

    /// The simulated board clock, in ticks.
    std::uint64_t current_tick = 0;

    /// Bytes from the host, waiting for the core to read them.
    ByteQueue<4096> to_board;

    /// Bytes from the core, waiting for the host to take them.
    ByteQueue<4096> to_host;
}

namespace epsilon::hal
{
    void init()
    {
    }

    std::uint64_t ticks()
    {
        return current_tick;
    }

    std::uint32_t ticks_per_second()
    {
        return TICKS_PER_SECOND;
    }

    std::size_t read_from_host(std::span<std::uint8_t> buffer)
    {
        return to_board.pop(buffer);
    }

    std::size_t write_to_host(std::span<const std::uint8_t> bytes)
    {
        return to_host.push(bytes);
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

    void epsilon_desktop_start(void)
    {
        current_tick = 0;
        to_board.clear();
        to_host.clear();
        epsilon::hal::init();
        epsilon::setup();
    }

    void epsilon_desktop_advance(uint64_t ticks)
    {
        current_tick += ticks;
        epsilon::poll();
    }

    uint64_t epsilon_desktop_ticks(void)
    {
        return current_tick;
    }

    size_t epsilon_desktop_send_to_board(const uint8_t* data, size_t length)
    {
        if (data == nullptr)
        {
            return 0;
        }
        return to_board.push(std::span<const std::uint8_t>(data, length));
    }

    size_t epsilon_desktop_receive_from_board(uint8_t* buffer, size_t capacity)
    {
        if (buffer == nullptr)
        {
            return 0;
        }
        return to_host.pop(std::span<std::uint8_t>(buffer, capacity));
    }
}
