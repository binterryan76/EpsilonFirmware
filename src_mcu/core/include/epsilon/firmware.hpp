#pragma once

/// @file
/// The firmware core: everything a board does with the host, independent of the hardware. Each port creates one
/// Firmware (the desktop port one per simulated board), calls setup() once and poll() repeatedly.

#include <array>
#include <cstddef>
#include <cstdint>
#include <initializer_list>
#include <span>

#include "epsilon/framing.hpp"
#include "epsilon/link.hpp"
#include "epsilon/schema.hpp"

namespace epsilon
{
    /// Version of the firmware core. Reported to the host once IDENTIFY exists (stage 3).
    inline constexpr std::uint32_t FIRMWARE_VERSION = 2;

    /// Bytes of queued commands the board can hold. Each command takes its frame payload's length (timing and
    /// message). The host tracks the free space (ICommunicator.BoardCommandBufferSize until IDENTIFY reports it).
    inline constexpr std::size_t COMMAND_BUFFER_BYTES = 4096;

    /// The most queued commands the board can hold, whatever their size.
    inline constexpr std::size_t MAX_BUFFERED_COMMANDS = 512;

    /// Numbered frames the board keeps until the host acks them.
    inline constexpr std::size_t BOARD_WINDOW_FRAMES = 64;

    /// The board resends unacked frames after this long without an ack, in milliseconds. A round trip includes the
    /// host's scheduling, which on a desktop OS can take over 15 ms, so it matches the host's default
    /// (ICommunicator.ResendTimeout).
    inline constexpr std::uint32_t BOARD_RESEND_TIMEOUT_MS = 50;

    /// How a queued command's start is given, in the timing prefix of its frame.
    enum class TimingMode : std::uint8_t
    {
        AFTER_PREVIOUS = 0, ///< Start this many ticks after the previous queued command finished.
        AT_CLOCK = 1,       ///< Start when the virtual clock reaches this tick.
    };

    /// The firmware core of one board.
    class Firmware
    {
    public:
        /// Sets up the core. Called once, after epsilon::hal::init(); also simulates a power-up on the desktop port.
        void setup();

        /// Does the core's pending work (reading from the host, running commands, sending replies) and returns.
        /// Never blocks. Called repeatedly by the port.
        void poll();

        /// @return The id chosen at setup(), reported in CLOCK_SYNC_RESPONSE so the host notices a reboot.
        std::uint32_t restart_id() const
        {
            return restart_id_;
        }

        /// @return What the board is doing.
        protocol::RUN_STATE run_state() const
        {
            return run_state_;
        }

        /// @return The number of queued commands buffered and not started.
        std::size_t buffered_count() const
        {
            return command_count_;
        }

        // Test hooks, used by the desktop port's C API.

        /// Stops (or allows) starting queued commands, so a test can keep them in the buffer.
        /// @param hold True to hold commands in the buffer.
        void hold_commands(bool hold)
        {
            hold_ = hold;
        }

        /// Finishes the oldest buffered command at once, as if it had run successfully.
        /// @return False if the buffer is empty or the board can't send the completion yet.
        bool complete_next();

        /// Stops as if something on the board had stopped it: discards the buffer and reports the state.
        /// @param state The state to report (EMERGENCY_STOPPED or FAULTED).
        void report_stop(protocol::RUN_STATE state);

    private:
        /// A queued command in the buffer.
        struct BufferedCommand
        {
            std::uint64_t timing = 0;                  ///< Ticks, meaning given by mode.
            std::uint16_t number = 0;                  ///< The command's number (low 16 bits).
            std::uint16_t offset = 0;                  ///< Where its message starts in buffer_bytes_.
            std::uint8_t payload_length = 0;           ///< Its frame payload's length: what it takes in the buffer.
            std::uint8_t message_length = 0;           ///< Its message's length (stored without the timing prefix).
            TimingMode mode = TimingMode::AFTER_PREVIOUS; ///< How its start is given.
        };

        /// The command being run.
        struct ActiveCommand
        {
            BufferedCommand command{};                         ///< The command as it was buffered.
            std::array<std::uint8_t, link::MAX_PAYLOAD> bytes{}; ///< Its message bytes (decoded values point here).
            protocol::Message message{};                       ///< Its decoded message.
            std::uint64_t started_at = 0;                      ///< Real tick it started.
            std::uint64_t ends_at = 0;                         ///< Real tick it ends (scheduled) or times out.
        };

        void read_from_host(std::uint64_t now);
        void handle_frame(std::uint64_t now);
        bool handle_queued(const link::Delivery& delivery);
        void handle_immediate(const link::Delivery& delivery, std::uint64_t now);
        void clear_queue(const link::Delivery* clearing);
        void run_commands(std::uint64_t now);
        bool start_front(std::uint64_t now);
        bool step_active(std::uint64_t now);
        bool finish_active(std::uint64_t now, protocol::COMMAND_STATUS status, std::span<const std::uint8_t> data,
            bool conditional);
        std::size_t conditional_result(std::uint64_t now, bool& done, protocol::COMMAND_STATUS& status,
            std::span<std::uint8_t> data);
        void update_virtual_clock(std::uint64_t now);
        void reset_time_scale(std::uint64_t now);
        void send_status();
        void send_error(protocol::BOARD_ERROR code, std::uint32_t line);
        bool send(protocol::MessageCode code, std::initializer_list<protocol::RawValue> values);
        void transmit(std::uint64_t now);
        void flush_to_host();
        std::uint64_t milliseconds_to_ticks(std::uint64_t milliseconds) const;
        std::uint64_t microseconds_to_ticks(std::uint64_t microseconds) const;

        link::Link<BOARD_WINDOW_FRAMES> link_{};

        std::array<std::uint8_t, framing::MAX_ENCODED_LENGTH> rx_frame_{}; ///< Encoded frame being received.
        std::size_t rx_length_ = 0;
        bool rx_overflow_ = false; ///< The frame being received is too long; drop it at the next delimiter.

        std::array<std::uint8_t, 1024> tx_bytes_{}; ///< Encoded frames waiting for hal::write_to_host().
        std::size_t tx_head_ = 0;
        std::size_t tx_count_ = 0;

        std::array<std::uint8_t, COMMAND_BUFFER_BYTES> buffer_bytes_{};
        std::size_t bytes_head_ = 0;
        std::size_t bytes_used_ = 0;
        std::array<BufferedCommand, MAX_BUFFERED_COMMANDS> commands_{};
        std::size_t command_head_ = 0;
        std::size_t command_count_ = 0;
        std::uint64_t queued_received_ = 0; ///< Queued frames received in order this session: the next command's number.

        ActiveCommand active_{};
        bool has_active_ = false;
        std::uint64_t last_finished_at_ = 0; ///< Real tick the previous command finished.

        protocol::RUN_STATE run_state_ = protocol::RUN_STATE::RUNNING;
        bool any_finished_ = false;
        std::uint16_t last_finished_ = 0;
        std::uint32_t restart_id_ = 0;
        bool hold_ = false;

        bool discarding_ = false;     ///< Queued frames sent before a clearing immediate are still arriving.
        std::uint8_t discard_until_ = 0; ///< The clearing immediate's sequence number.

        double virtual_ticks_ = 0;     ///< The virtual clock (see "Virtual Clock" in the protocol).
        std::uint64_t last_clock_update_ = 0;
        float time_scale_ = 1.0f;      ///< k.
        float time_scale_target_ = 1.0f;
        float time_scale_ramp_ = 0.0f; ///< k per second; 0 jumps.
        bool time_scale_pending_ = false; ///< A SET_TIME_SCALE_NOW waits for its start tick.
        std::uint64_t time_scale_pending_at_ = 0;
        float time_scale_pending_target_ = 1.0f;
        float time_scale_pending_ramp_ = 0.0f;
    };
}
