#include "epsilon/firmware.hpp"

#include <bit>

#include "epsilon/hal.hpp"
#include "epsilon/vlq.hpp"

namespace epsilon
{
    using protocol::BOARD_ERROR;
    using protocol::COMMAND_STATUS;
    using protocol::MessageCode;
    using protocol::RawValue;
    using protocol::RUN_STATE;

    namespace
    {
        /// The file name reported in ERROR messages.
        constexpr char FILE_NAME[] = "firmware.cpp";

        /// Ack-only frames are sent this long after a numbered frame arrives, if nothing else went, in microseconds.
        constexpr std::uint64_t ACK_DELAY_US = 1000;

        /// Values per MOVE_INTO_ENDSTOPS entry, and where the entries start.
        constexpr std::size_t ENDSTOP_FIELDS = 6;
        constexpr std::size_t FIRST_ENDSTOP = 2;

        /// Makes a raw value from a number.
        RawValue value(std::uint64_t bits)
        {
            return RawValue{bits, nullptr, 0};
        }

        /// True if sequence number @p a comes before @p b (within half the sequence space).
        bool before(std::uint8_t a, std::uint8_t b)
        {
            const auto distance = static_cast<std::uint8_t>(b - a);
            return distance != 0 && distance < link::MAX_WINDOW;
        }
    }

    void Firmware::setup()
    {
        const std::uint64_t now = hal::ticks();
        restart_id_ = hal::random_u32();
        link_.init(link::Timing{milliseconds_to_ticks(BOARD_RESEND_TIMEOUT_MS), microseconds_to_ticks(ACK_DELAY_US)});
        // After a restart the host still talks in its old session; the board asks it to start a new one.
        link_.start_sessions_on_demand(restart_id_);

        rx_length_ = 0;
        rx_overflow_ = false;
        tx_head_ = 0;
        tx_count_ = 0;
        queued_received_ = 0;
        has_active_ = false;
        bytes_head_ = 0;
        bytes_used_ = 0;
        command_head_ = 0;
        command_count_ = 0;
        last_finished_at_ = now;
        run_state_ = RUN_STATE::RUNNING;
        any_finished_ = false;
        last_finished_ = 0;
        hold_ = false;
        discarding_ = false;
        last_clock_update_ = now;
        virtual_ticks_ = static_cast<double>(now);
        reset_time_scale(now);
    }

    void Firmware::poll()
    {
        const std::uint64_t now = hal::ticks();
        update_virtual_clock(now);
        read_from_host(now);
        run_commands(now);
        transmit(now);
        flush_to_host();
    }

    bool Firmware::complete_next()
    {
        const std::uint64_t now = hal::ticks();
        if (!has_active_ && !start_front(now))
        {
            return false;
        }
        bool done = false;
        COMMAND_STATUS status = COMMAND_STATUS::SUCCESS;
        std::array<std::uint8_t, link::MAX_PAYLOAD> data{};
        const std::size_t length = conditional_result(now, done, status, data);
        const bool conditional = active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::MOVE_INTO_ENDSTOPS) ||
            active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::WAIT_FOR_TEMP);
        return finish_active(now, COMMAND_STATUS::SUCCESS, std::span<const std::uint8_t>(data.data(), length), conditional);
    }

    void Firmware::report_stop(RUN_STATE state)
    {
        clear_queue(nullptr);
        run_state_ = state;
        send_status();
    }

    void Firmware::read_from_host(std::uint64_t now)
    {
        std::array<std::uint8_t, 64> chunk{};
        std::size_t count = 0;
        while ((count = hal::read_from_host(chunk)) > 0)
        {
            for (std::size_t i = 0; i < count; ++i)
            {
                const std::uint8_t byte = chunk[i];
                if (byte == framing::DELIMITER)
                {
                    if (!rx_overflow_ && rx_length_ > 0)
                    {
                        handle_frame(now);
                    }
                    else if (rx_overflow_)
                    {
                        link_.corrupted_frame_received();
                    }
                    rx_length_ = 0;
                    rx_overflow_ = false;
                }
                else if (rx_length_ < rx_frame_.size())
                {
                    rx_frame_[rx_length_++] = byte;
                }
                else
                {
                    rx_overflow_ = true;
                }
            }
        }
    }

    void Firmware::handle_frame(std::uint64_t now)
    {
        std::array<std::uint8_t, framing::MAX_CONTENT_LENGTH> content{};
        const framing::FramingResult decoded =
            framing::decode(std::span<const std::uint8_t>(rx_frame_.data(), rx_length_), content);
        if (decoded.error != framing::Error::None)
        {
            link_.corrupted_frame_received();
            return;
        }

        const link::ReceiveResult result = link_.receive(std::span<const std::uint8_t>(content.data(), decoded.length), now,
            [this, now](const link::Delivery& delivery)
            {
                if (delivery.immediate)
                {
                    handle_immediate(delivery, now);
                    return true;
                }
                return handle_queued(delivery);
            });

        if (result.session_reset)
        {
            // A new host session numbers commands from 0 again, and nothing buffered belongs to it.
            clear_queue(nullptr);
            queued_received_ = 0;
            discarding_ = false;
            return;
        }

        // Every queued frame sent before the clearing immediate has now arrived.
        if (discarding_ && !before(static_cast<std::uint8_t>(link_.expected() - 1), discard_until_))
        {
            discarding_ = false;
        }
    }

    bool Firmware::handle_queued(const link::Delivery& delivery)
    {
        const std::span<const std::uint8_t> payload = delivery.payload;
        std::size_t position = 1;
        std::uint64_t timing = 0;
        protocol::Message message{};
        const bool timing_valid = payload.size() > 1 && payload[0] <= static_cast<std::uint8_t>(TimingMode::AT_CLOCK) &&
            vlq::read(payload, position, timing);
        const std::span<const std::uint8_t> bytes = timing_valid ? payload.subspan(position) : std::span<const std::uint8_t>();
        const protocol::CodecResult decoded = timing_valid ? protocol::decode(bytes, message) : protocol::CodecResult{};
        const bool valid = timing_valid && decoded.error == protocol::Error::None && decoded.length == bytes.size() &&
            message.definition->message_kind == protocol::MessageKind::QUEUED;

        // Commands sent before a clearing immediate, or while stopped, are dropped but still numbered.
        const bool drop = !valid || (discarding_ && before(delivery.sequence, discard_until_)) || run_state_ != RUN_STATE::RUNNING;
        if (!drop &&
            (bytes_used_ + payload.size() > COMMAND_BUFFER_BYTES || command_count_ >= MAX_BUFFERED_COMMANDS))
        {
            // No room: refuse the frame, so it isn't acked and the host sends it again later.
            return false;
        }

        const auto number = static_cast<std::uint16_t>(queued_received_++);
        if (!valid)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return true;
        }
        if (drop)
        {
            return true;
        }

        hal::trace_message(bytes, true);
        BufferedCommand& command = commands_[(command_head_ + command_count_) % MAX_BUFFERED_COMMANDS];
        command.timing = timing;
        command.number = number;
        command.offset = static_cast<std::uint16_t>((bytes_head_ + bytes_used_) % COMMAND_BUFFER_BYTES);
        command.payload_length = static_cast<std::uint8_t>(payload.size());
        command.message_length = static_cast<std::uint8_t>(bytes.size());
        command.mode = static_cast<TimingMode>(payload[0]);
        for (std::size_t i = 0; i < bytes.size(); ++i)
        {
            buffer_bytes_[(command.offset + i) % COMMAND_BUFFER_BYTES] = bytes[i];
        }
        bytes_used_ += payload.size();
        ++command_count_;
        return true;
    }

    void Firmware::handle_immediate(const link::Delivery& delivery, std::uint64_t now)
    {
        protocol::Message message{};
        const protocol::CodecResult decoded = protocol::decode(delivery.payload, message);
        if (decoded.error != protocol::Error::None || decoded.length != delivery.payload.size() ||
            message.definition->message_kind != protocol::MessageKind::IMMEDIATE)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return;
        }
        hal::trace_message(delivery.payload, false);

        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::EMERGENCY_STOP:
            clear_queue(&delivery);
            run_state_ = RUN_STATE::EMERGENCY_STOPPED;
            send_status();
            break;
        case MessageCode::PAUSE:
            clear_queue(&delivery);
            if (run_state_ != RUN_STATE::EMERGENCY_STOPPED)
            {
                run_state_ = RUN_STATE::PAUSED;
            }
            send_status();
            break;
        case MessageCode::RESUME:
            if (run_state_ == RUN_STATE::PAUSED)
            {
                run_state_ = RUN_STATE::RUNNING;
            }
            break;
        case MessageCode::CLEAR_FAULTS:
        case MessageCode::RESET:
            clear_queue(&delivery);
            run_state_ = RUN_STATE::RUNNING;
            break;
        case MessageCode::STATUS_QUERY:
            send_status();
            break;
        case MessageCode::CLOCK_SYNC_REQUEST:
            send(MessageCode::CLOCK_SYNC_RESPONSE, {value(hal::ticks()), value(restart_id_), value(0)});
            break;
        case MessageCode::SET_TIME_SCALE_NOW:
            time_scale_pending_ = true;
            time_scale_pending_target_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[0].bits));
            time_scale_pending_ramp_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[1].bits));
            time_scale_pending_at_ = message.values[2].bits == 0 ? now : message.values[2].bits;
            break;
        default:
            // BABYSTEP, SET_TEMPERATURE_OFFSET and SET_PIN_OUTPUT need motion, heaters and outputs (stages 3 to 5).
            break;
        }
    }

    void Firmware::clear_queue(const link::Delivery* clearing)
    {
        const std::uint64_t now = hal::ticks();
        has_active_ = false;
        bytes_head_ = 0;
        bytes_used_ = 0;
        command_head_ = 0;
        command_count_ = 0;
        last_finished_at_ = now;
        reset_time_scale(now);

        // Queued frames sent before this one may still be on their way (it overtook them); drop them when they arrive.
        if (clearing != nullptr && !clearing->unsequenced && clearing->ahead > 0 &&
            (!discarding_ || before(discard_until_, clearing->sequence)))
        {
            discarding_ = true;
            discard_until_ = clearing->sequence;
        }
    }

    void Firmware::run_commands(std::uint64_t now)
    {
        while (true)
        {
            if (!has_active_ && (hold_ || !start_front(now)))
            {
                return;
            }
            if (!step_active(now))
            {
                return;
            }
        }
    }

    bool Firmware::start_front(std::uint64_t now)
    {
        if (run_state_ != RUN_STATE::RUNNING || command_count_ == 0)
        {
            return false;
        }
        const BufferedCommand& front = commands_[command_head_];
        if (!hold_)
        {
            const bool due = front.mode == TimingMode::AT_CLOCK ? virtual_ticks_ >= static_cast<double>(front.timing)
                                                                 : now >= last_finished_at_ + front.timing;
            if (!due)
            {
                return false;
            }
        }

        active_.command = front;
        for (std::size_t i = 0; i < front.message_length; ++i)
        {
            active_.bytes[i] = buffer_bytes_[(front.offset + i) % COMMAND_BUFFER_BYTES];
        }
        protocol::decode(std::span<const std::uint8_t>(active_.bytes.data(), front.message_length), active_.message);
        active_.started_at = now;
        active_.ends_at = now;

        const protocol::Message& message = active_.message;
        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::BLINK_PIN:
            active_.ends_at = now + message.values[1].bits *
                (microseconds_to_ticks(message.values[2].bits) + microseconds_to_ticks(message.values[3].bits));
            break;
        case MessageCode::WAIT_FOR_TEMP:
            active_.ends_at = now + milliseconds_to_ticks(message.values[3].bits);
            break;
        case MessageCode::MOVE_INTO_ENDSTOPS:
            active_.ends_at = now + milliseconds_to_ticks(message.values[0].bits);
            break;
        case MessageCode::SET_TIME_SCALE:
            time_scale_target_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[0].bits));
            time_scale_ramp_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[1].bits));
            break;
        default:
            // SET_TARGET_TEMP and TURN_HEATER_OFF take no time (heaters arrive in stage 4).
            break;
        }

        // The buffer space is freed (and reported) when the command finishes.
        command_head_ = (command_head_ + 1) % MAX_BUFFERED_COMMANDS;
        --command_count_;
        has_active_ = true;
        return true;
    }

    bool Firmware::step_active(std::uint64_t now)
    {
        bool done = false;
        COMMAND_STATUS status = COMMAND_STATUS::SUCCESS;
        std::array<std::uint8_t, link::MAX_PAYLOAD> data{};
        const std::size_t length = conditional_result(now, done, status, data);
        const auto code = static_cast<MessageCode>(active_.message.definition->code);
        const bool conditional = code == MessageCode::MOVE_INTO_ENDSTOPS || code == MessageCode::WAIT_FOR_TEMP;
        if (!conditional)
        {
            done = now >= active_.ends_at;
        }
        if (!done)
        {
            return false;
        }
        // A scheduled command ends exactly when planned, so the next AFTER_PREVIOUS command doesn't drift.
        const std::uint64_t finished_at = conditional ? now : active_.ends_at;
        return finish_active(finished_at, status, std::span<const std::uint8_t>(data.data(), length), conditional);
    }

    std::size_t Firmware::conditional_result(std::uint64_t now, bool& done, COMMAND_STATUS& status,
        std::span<std::uint8_t> data)
    {
        const protocol::Message& message = active_.message;
        std::array<RawValue, protocol::MAX_VALUES> values{};
        std::size_t count = 0;

        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::WAIT_FOR_TEMP:
        {
            const std::uint64_t temperature = hal::read_temperature(static_cast<std::uint8_t>(message.values[0].bits));
            done = temperature >= message.values[1].bits && temperature <= message.values[2].bits;
            values[count++] = value(temperature);
            break;
        }
        case MessageCode::MOVE_INTO_ENDSTOPS:
        {
            const std::uint64_t endstops = message.values[1].bits;
            bool all_triggered = true;
            values[count++] = value(endstops);
            for (std::size_t i = 0; i < endstops; ++i)
            {
                const std::size_t first = FIRST_ENDSTOP + i * ENDSTOP_FIELDS;
                const auto pin = static_cast<std::uint8_t>(message.values[first].bits);
                const bool triggered = hal::read_digital(pin) != (message.values[first + 1].bits != 0);
                all_triggered = all_triggered && triggered;
                values[count++] = value(pin);
                values[count++] = value(triggered ? 1 : 0);
            }
            done = all_triggered;
            break;
        }
        default:
            return 0;
        }

        if (!done && now >= active_.ends_at)
        {
            done = true;
            status = COMMAND_STATUS::TIMED_OUT;
        }
        const protocol::CodecResult encoded = protocol::encode_result(static_cast<MessageCode>(message.definition->code),
            std::span<const RawValue>(values.data(), count), data);
        return encoded.error == protocol::Error::None ? encoded.length : 0;
    }

    bool Firmware::finish_active(std::uint64_t now, COMMAND_STATUS status, std::span<const std::uint8_t> data,
        bool conditional)
    {
        // The completion and the freed space must both reach the host.
        if (link_.free_slots() < 2)
        {
            return false;
        }
        const BufferedCommand& command = active_.command;
        if (conditional)
        {
            send(MessageCode::COMMAND_RESULT, {value(command.number), value(static_cast<std::uint8_t>(status)), value(now),
                RawValue{0, data.data(), data.size()}});
        }
        else
        {
            send(MessageCode::COMMAND_COMPLETE, {value(command.number), value(now)});
        }
        send(MessageCode::BUFFER_BYTES_FREED, {value(command.payload_length)});

        bytes_head_ = (bytes_head_ + command.payload_length) % COMMAND_BUFFER_BYTES;
        bytes_used_ -= command.payload_length;
        any_finished_ = true;
        last_finished_ = command.number;
        last_finished_at_ = now;
        has_active_ = false;
        return true;
    }

    void Firmware::update_virtual_clock(std::uint64_t now)
    {
        if (time_scale_pending_ && now >= time_scale_pending_at_)
        {
            time_scale_pending_ = false;
            time_scale_target_ = time_scale_pending_target_;
            time_scale_ramp_ = time_scale_pending_ramp_;
        }

        const std::uint64_t elapsed = now - last_clock_update_;
        last_clock_update_ = now;
        virtual_ticks_ += static_cast<double>(elapsed) * time_scale_;

        if (time_scale_ != time_scale_target_)
        {
            const float step = time_scale_ramp_ <= 0.0f
                ? 1.0f
                : time_scale_ramp_ * static_cast<float>(elapsed) / static_cast<float>(hal::ticks_per_second());
            if (time_scale_ < time_scale_target_)
            {
                time_scale_ = time_scale_ + step >= time_scale_target_ ? time_scale_target_ : time_scale_ + step;
            }
            else
            {
                time_scale_ = time_scale_ - step <= time_scale_target_ ? time_scale_target_ : time_scale_ - step;
            }
        }
    }

    void Firmware::reset_time_scale(std::uint64_t now)
    {
        // Nothing is scheduled any more, so the virtual clock can rejoin the real one.
        time_scale_ = 1.0f;
        time_scale_target_ = 1.0f;
        time_scale_ramp_ = 0.0f;
        time_scale_pending_ = false;
        virtual_ticks_ = static_cast<double>(now);
        last_clock_update_ = now;
    }

    void Firmware::send_status()
    {
        send(MessageCode::STATUS_REPORT,
            {value(static_cast<std::uint8_t>(run_state_)), value(any_finished_ ? 1 : 0), value(last_finished_)});
    }

    void Firmware::send_error(BOARD_ERROR code, std::uint32_t line)
    {
        send(MessageCode::ERROR, {value(static_cast<std::uint8_t>(code)), value(line),
            RawValue{0, reinterpret_cast<const std::uint8_t*>(FILE_NAME), sizeof(FILE_NAME) - 1}});
    }

    bool Firmware::send(MessageCode code, std::initializer_list<RawValue> values)
    {
        std::array<std::uint8_t, link::MAX_PAYLOAD> payload{};
        const protocol::CodecResult encoded =
            protocol::encode(code, std::span<const RawValue>(values.begin(), values.size()), payload);
        return encoded.error == protocol::Error::None &&
            link_.queue(std::span<const std::uint8_t>(payload.data(), encoded.length), false);
    }

    void Firmware::transmit(std::uint64_t now)
    {
        link_.poll(now, [this](std::span<const std::uint8_t> content)
            {
                std::array<std::uint8_t, framing::MAX_ENCODED_LENGTH> encoded{};
                const framing::FramingResult result = framing::encode(content, encoded);
                if (result.error != framing::Error::None || tx_count_ + result.length > tx_bytes_.size())
                {
                    return false;
                }
                for (std::size_t i = 0; i < result.length; ++i)
                {
                    tx_bytes_[(tx_head_ + tx_count_ + i) % tx_bytes_.size()] = encoded[i];
                }
                tx_count_ += result.length;
                return true;
            });
    }

    void Firmware::flush_to_host()
    {
        while (tx_count_ > 0)
        {
            // Write the contiguous part up to the end of the ring.
            const std::size_t contiguous = tx_head_ + tx_count_ <= tx_bytes_.size() ? tx_count_ : tx_bytes_.size() - tx_head_;
            const std::size_t written =
                hal::write_to_host(std::span<const std::uint8_t>(tx_bytes_.data() + tx_head_, contiguous));
            if (written == 0)
            {
                return;
            }
            tx_head_ = (tx_head_ + written) % tx_bytes_.size();
            tx_count_ -= written;
        }
    }

    std::uint64_t Firmware::milliseconds_to_ticks(std::uint64_t milliseconds) const
    {
        return milliseconds * hal::ticks_per_second() / 1000;
    }

    std::uint64_t Firmware::microseconds_to_ticks(std::uint64_t microseconds) const
    {
        return microseconds * hal::ticks_per_second() / 1'000'000;
    }
}
