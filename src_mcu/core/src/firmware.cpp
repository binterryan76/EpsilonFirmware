#include "epsilon/firmware.hpp"

#include <bit>
#include <cstring>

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
        at_clock_reference_ = 0;
        assembly_length_ = 0;
        assembly_drop_ = false;
        bytes_freed_ = 0;
        progress_dirty_ = false;
        last_progress_at_ = now;
        last_finished_tick_ = now;
        tx_packer_.clear();
        identity_pending_ = false;
        next_listed_pin_ = hal::pins().size();
        release_active();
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
        cancelling_ = false;
        pending_fault_count_ = 0;
        fault_status_pending_ = false;
        watch_count_ = 0;
        forget_steppers();
        last_heard_at_ = now;
        communication_timed_out_ = false;
        last_clock_update_ = now;
        virtual_ticks_ = static_cast<double>(now);
        reset_time_scale(now);
    }

    void Firmware::poll()
    {
        const std::uint64_t now = hal::ticks();
        update_virtual_clock(now);
        read_from_host(now);
        check_host_silence(now);
        motion_service(now);
        drain_steps(now);
        run_commands(now);
        send_identity();
        send_faults();
        poll_watches(now);
        if (progress_dirty_ && now - last_progress_at_ >= milliseconds_to_ticks(PROGRESS_INTERVAL_MS))
        {
            send_progress(now);
        }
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
        std::array<std::uint8_t, packing::MAX_MESSAGE_LENGTH> data{};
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

    void Firmware::report_fault(protocol::FAULT code, std::uint32_t entity, std::int64_t detail)
    {
        clear_queue(nullptr);
        turn_heaters_off();
        disable_motors();
        run_state_ = RUN_STATE::FAULTED;
        if (pending_fault_count_ < pending_faults_.size())
        {
            pending_faults_[pending_fault_count_++] = PendingFault{code, entity, hal::ticks(), detail};
        }
        fault_status_pending_ = true;
        send_faults();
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

        // Any intact frame shows the host is still there, whatever the link does with it.
        last_heard_at_ = now;
        const link::ReceiveResult result = link_.receive(std::span<const std::uint8_t>(content.data(), decoded.length), now,
            [this, now](const link::Delivery& delivery)
            {
                if (delivery.immediate)
                {
                    // Immediate entries are always whole messages.
                    if (!packing::is_valid(delivery.payload))
                    {
                        send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
                        return true;
                    }
                    packing::for_each_part(delivery.payload, [this, &delivery, now](const packing::Part& part)
                        {
                            if (part.last)
                            {
                                handle_immediate(part.bytes, delivery, now);
                            }
                            else
                            {
                                send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
                            }
                        });
                    return true;
                }
                return handle_queued(delivery);
            });

        if (result.session_reset)
        {
            // A new host session numbers commands and counts bytes from 0 again, and nothing buffered or waiting to be
            // sent belongs to it.
            clear_queue(nullptr);
            queued_received_ = 0;
            at_clock_reference_ = 0;
            assembly_length_ = 0;
            assembly_drop_ = false;
            bytes_freed_ = 0;
            progress_dirty_ = false;
            any_finished_ = false;
            last_finished_ = 0;
            tx_packer_.clear();
            identity_pending_ = false;
            next_listed_pin_ = hal::pins().size();
            discarding_ = false;
            cancelling_ = false;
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
        if (!packing::is_valid(payload))
        {
            // The frame's commands can't be counted, so command numbers no longer match the host's.
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return true;
        }

        // Commands sent before a clearing immediate, or while stopped, are dropped but still numbered.
        const bool drop = (discarding_ && before(delivery.sequence, discard_until_)) || run_state_ != RUN_STATE::RUNNING;
        if (!drop)
        {
            // Every command this frame completes must fit, or the whole frame is refused: it isn't acked, so the host
            // sends it again later. Counting each whole command is conservative (some may be dropped or invalid).
            std::size_t needed = 0;
            std::size_t commands = 0;
            std::size_t arriving = assembly_length_;
            packing::for_each_part(payload, [&](const packing::Part& part)
                {
                    arriving += part.bytes.size();
                    if (part.last)
                    {
                        needed += arriving;
                        ++commands;
                        arriving = 0;
                    }
                });
            if (bytes_used_ + needed > COMMAND_BUFFER_BYTES || command_count_ + commands > MAX_BUFFERED_COMMANDS)
            {
                return false;
            }
        }

        packing::for_each_part(payload, [this, drop](const packing::Part& part)
            {
                for (const std::uint8_t byte : part.bytes)
                {
                    if (assembly_length_ < assembly_.size())
                    {
                        assembly_[assembly_length_] = byte;
                    }
                    ++assembly_length_;
                }
                if (part.last)
                {
                    handle_command(drop || assembly_drop_);
                    assembly_length_ = 0;
                    assembly_drop_ = false;
                }
            });
        return true;
    }

    bool Firmware::inject_queued(std::span<const std::uint8_t> command)
    {
        if (command.size() > assembly_.size() || bytes_used_ + command.size() > COMMAND_BUFFER_BYTES ||
            command_count_ >= MAX_BUFFERED_COMMANDS || assembly_length_ > 0)
        {
            return false;
        }
        for (std::size_t i = 0; i < command.size(); ++i)
        {
            assembly_[i] = command[i];
        }
        assembly_length_ = command.size();
        handle_command(run_state_ != RUN_STATE::RUNNING);
        assembly_length_ = 0;
        return true;
    }

    void Firmware::handle_command(bool drop)
    {
        // Every command is numbered and its timing followed, even one that is dropped, so the board and the host
        // keep agreeing on both.
        const auto number = static_cast<std::uint16_t>(queued_received_++);
        if (cancelling_)
        {
            drop = true;
            cancelling_ = static_cast<std::uint16_t>(number + 1) != cancel_end_;
        }
        const std::size_t length = assembly_length_;
        const std::span<const std::uint8_t> command(assembly_.data(), length <= assembly_.size() ? length : 0);
        std::size_t position = 1;
        std::uint64_t timing = 0;
        const bool timing_valid = command.size() > 1 && command[0] <= static_cast<std::uint8_t>(TimingMode::AT_CLOCK) &&
            vlq::read(command, position, timing);
        const auto mode = timing_valid ? static_cast<TimingMode>(command[0]) : TimingMode::AFTER_PREVIOUS;
        if (timing_valid && mode == TimingMode::AT_CLOCK)
        {
            at_clock_reference_ += static_cast<std::uint64_t>(vlq::zigzag_decode(timing));
            timing = at_clock_reference_;
        }

        const std::span<const std::uint8_t> bytes = timing_valid ? command.subspan(position) : std::span<const std::uint8_t>();
        protocol::Message message{};
        const protocol::CodecResult decoded = timing_valid ? protocol::decode(bytes, message) : protocol::CodecResult{};
        const bool valid = timing_valid && decoded.error == protocol::Error::None && decoded.length == bytes.size() &&
            message.definition->message_kind == protocol::MessageKind::QUEUED;
        if (!valid)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
        }
        if (!valid || drop)
        {
            free_bytes(length);
            return;
        }

        hal::trace_message(bytes, true);
        BufferedCommand& buffered = commands_[(command_head_ + command_count_) % MAX_BUFFERED_COMMANDS];
        buffered.timing = timing;
        buffered.number = number;
        buffered.offset = static_cast<std::uint16_t>((bytes_head_ + bytes_used_) % COMMAND_BUFFER_BYTES);
        buffered.length = static_cast<std::uint16_t>(length);
        buffered.message_length = static_cast<std::uint16_t>(bytes.size());
        buffered.mode = mode;
        for (std::size_t i = 0; i < bytes.size(); ++i)
        {
            buffer_bytes_[(buffered.offset + i) % COMMAND_BUFFER_BYTES] = bytes[i];
        }
        bytes_used_ += length;
        ++command_count_;
    }

    void Firmware::handle_immediate(std::span<const std::uint8_t> bytes, const link::Delivery& delivery, std::uint64_t now)
    {
        protocol::Message message{};
        const protocol::CodecResult decoded = protocol::decode(bytes, message);
        if (decoded.error != protocol::Error::None || decoded.length != bytes.size() ||
            message.definition->message_kind != protocol::MessageKind::IMMEDIATE)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return;
        }
        hal::trace_message(bytes, false);

        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::EMERGENCY_STOP:
            clear_queue(&delivery);
            turn_heaters_off();
            disable_motors();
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
            clear_queue(&delivery);
            run_state_ = RUN_STATE::RUNNING;
            break;
        case MessageCode::RESET:
            // Back to the state after power-up, keeping the link session and the restart id.
            clear_queue(&delivery);
            turn_heaters_off();
            disable_motors();
            forget_steppers();
            watch_count_ = 0;
            communication_timed_out_ = false;
            run_state_ = RUN_STATE::RUNNING;
            break;
        case MessageCode::STATUS_QUERY:
            send_status();
            break;
        case MessageCode::WATCH_PIN:
            watch_pin(static_cast<std::uint8_t>(message.values[0].bits), microseconds_to_ticks(message.values[1].bits),
                static_cast<protocol::PIN_EDGES>(message.values[2].bits), now);
            break;
        case MessageCode::HEATERS_OFF:
            turn_heaters_off();
            break;
        case MessageCode::MOTORS_DISABLE:
            disable_motors();
            break;
        case MessageCode::CANCEL_FROM:
            cancel_from(static_cast<std::uint16_t>(message.values[0].bits), static_cast<std::uint16_t>(message.values[1].bits));
            break;
        case MessageCode::IDENTIFY:
            identity_pending_ = true;
            next_listed_pin_ = 0;
            send_identity();
            break;
        case MessageCode::CLOCK_SYNC_REQUEST:
            send(MessageCode::CLOCK_SYNC_RESPONSE,
                {value(hal::ticks()), value(restart_id_), value(communication_timed_out_ ? 1 : 0)});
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
        // Discarded commands (the active one included) leave the buffer too; a command still arriving is dropped
        // when its last part comes.
        free_bytes(bytes_used_);
        assembly_drop_ = assembly_drop_ || assembly_length_ > 0;
        release_active();
        stop_motion();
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

    void Firmware::watch_pin(std::uint8_t pin, std::uint64_t debounce, protocol::PIN_EDGES edges, std::uint64_t now)
    {
        std::size_t index = 0;
        while (index < watch_count_ && watches_[index].pin != pin)
        {
            ++index;
        }
        if (edges == protocol::PIN_EDGES::NONE)
        {
            if (index < watch_count_)
            {
                watches_[index] = watches_[--watch_count_];
            }
            return;
        }
        if (index == watch_count_)
        {
            if (watch_count_ == watches_.size() || pin >= hal::pins().size())
            {
                send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
                return;
            }
            ++watch_count_;
        }

        // The current level is reported once, so the host knows where the pin starts.
        const bool level = hal::read_digital(pin);
        watches_[index] = PinWatch{pin, edges, debounce, level, level, now, true, level, now};
    }

    void Firmware::poll_watches(std::uint64_t now)
    {
        for (std::size_t i = 0; i < watch_count_; ++i)
        {
            PinWatch& watch = watches_[i];
            const bool reading = hal::read_digital(watch.pin);
            if (reading != watch.candidate)
            {
                watch.candidate = reading;
                watch.candidate_since = now;
            }
            if (watch.candidate != watch.level && now - watch.candidate_since >= watch.debounce)
            {
                watch.level = watch.candidate;
                const auto edges = static_cast<std::uint8_t>(watch.edges);
                const auto edge = static_cast<std::uint8_t>(watch.level ? protocol::PIN_EDGES::RISING : protocol::PIN_EDGES::FALLING);
                // A watched change replaces one still waiting to be sent; an unwatched one leaves it.
                if ((edges & edge) != 0)
                {
                    watch.report_pending = true;
                    watch.reported_level = watch.level;
                    watch.settled_at = watch.candidate_since;
                }
            }
            if (watch.report_pending &&
                send(MessageCode::PIN_CHANGED, {value(watch.pin), value(watch.reported_level ? 1 : 0), value(watch.settled_at)}))
            {
                watch.report_pending = false;
            }
        }
    }

    void Firmware::check_host_silence(std::uint64_t now)
    {
        if (communication_timed_out_ || now - last_heard_at_ < milliseconds_to_ticks(HOST_SILENCE_TIMEOUT_MS))
        {
            return;
        }
        // The host is gone: shut down safely and say so in every CLOCK_SYNC_RESPONSE until RESET, so a host that comes
        // back rebuilds the machine. Watches stay, and so do the link and the restart id.
        communication_timed_out_ = true;
        clear_queue(nullptr);
        turn_heaters_off();
        disable_motors();
    }

    void Firmware::turn_heaters_off()
    {
        // Heaters arrive with the heater stage; until then the board has none to turn off.
    }

    void Firmware::disable_motors()
    {
        for (Stepper& stepper : steppers_)
        {
            if (stepper.configured)
            {
                enable_stepper(stepper, false);
            }
        }
    }

    void Firmware::configure_stepper(const protocol::Message& message)
    {
        const std::size_t index = static_cast<std::size_t>(message.values[0].bits);
        if (index >= MAX_STEPPERS)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return;
        }
        Stepper& stepper = steppers_[index];
        if (stepper.configured)
        {
            enable_stepper(stepper, false);
        }
        stepper.position = 0;
        stepper.velocity = 0;
        stepper.microstep = 0;
        stepper.generator.reset(0);
        stepper.queue.clear();
        stepper.loaded = false;
        stepper.configured = true;
        stepper.step_pin = static_cast<std::uint8_t>(message.values[1].bits);
        stepper.dir_pin = static_cast<std::uint8_t>(message.values[2].bits);
        stepper.enable_pin = static_cast<std::uint8_t>(message.values[3].bits);
        stepper.invert_dir = message.values[4].bits != 0;
        stepper.enable_high = message.values[5].bits != 0;
        hal::write_digital(stepper.step_pin, false);
        hal::write_digital(stepper.dir_pin, stepper.invert_dir);
        enable_stepper(stepper, true);
    }

    void Firmware::enable_stepper(Stepper& stepper, bool enabled)
    {
        stepper.enabled = enabled;
        if (stepper.enable_pin != NO_PIN)
        {
            hal::write_digital(stepper.enable_pin, enabled == stepper.enable_high);
        }
    }

    // MOVE's values: duration, the steppers mask, the segment count, then three values per segment.
    namespace
    {
        constexpr std::size_t MOVE_DURATION = 0;
        constexpr std::size_t MOVE_STEPPERS = 1;
        constexpr std::size_t MOVE_SEGMENT_COUNT = 2;
        constexpr std::size_t MOVE_FIRST_SEGMENT = 3;
        constexpr std::size_t MOVE_SEGMENT_FIELDS = 3; // ticks, position, velocity
    }

    bool Firmware::move_is_valid(const protocol::Message& message) const
    {
        // Each listed stepper, lowest first, must be set up and have segments adding up to exactly the duration, and
        // together they must use every segment.
        const std::uint64_t duration = message.values[MOVE_DURATION].bits;
        const std::uint64_t mask = message.values[MOVE_STEPPERS].bits;
        const std::size_t count = static_cast<std::size_t>(message.values[MOVE_SEGMENT_COUNT].bits);
        std::size_t segment = 0;
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            if ((mask & (std::uint64_t{1} << index)) == 0)
            {
                continue;
            }
            if (!steppers_[index].configured)
            {
                return false;
            }
            std::uint64_t ticks = 0;
            bool any = false;
            while (segment < count && (!any || ticks < duration))
            {
                ticks += message.values[MOVE_FIRST_SEGMENT + segment * MOVE_SEGMENT_FIELDS].bits;
                ++segment;
                any = true;
            }
            if (!any || ticks != duration)
            {
                return false;
            }
        }
        return segment == count;
    }

    void Firmware::start_move(const protocol::Message& message, std::uint64_t start)
    {
        // Each listed stepper's curve starts where its last one ended; any other stepper is at rest.
        const std::uint64_t duration = message.values[MOVE_DURATION].bits;
        move_steppers_ = message.values[MOVE_STEPPERS].bits;
        std::size_t segment = 0;
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            Stepper& stepper = steppers_[index];
            if ((move_steppers_ & (std::uint64_t{1} << index)) == 0)
            {
                stepper.velocity = 0;
                continue;
            }
            if (!stepper.enabled)
            {
                // A driver disabled by MOTORS_DISABLE (or a fault) is enabled again by the next move that uses it.
                enable_stepper(stepper, true);
            }
            stepper.segment = segment;
            std::uint64_t ticks = 0;
            do
            {
                ticks += message.values[MOVE_FIRST_SEGMENT + segment * MOVE_SEGMENT_FIELDS].bits;
                ++segment;
            } while (ticks < duration);
            stepper.segment_end = segment;
            stepper.segment_tick = start;
            stepper.loaded = false;
        }
    }

    void Firmware::motion_service(std::uint64_t now)
    {
        if (move_steppers_ == 0 || !has_active_)
        {
            return;
        }
        const protocol::Message& message = active_.message;
        const std::uint64_t until = now + microseconds_to_ticks(STEP_LEAD_US);
        const auto ticks_per_second = static_cast<motion::Real>(hal::ticks_per_second());
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            if ((move_steppers_ & (std::uint64_t{1} << index)) == 0)
            {
                continue;
            }
            Stepper& stepper = steppers_[index];
            while (true)
            {
                const std::size_t first = MOVE_FIRST_SEGMENT + stepper.segment * MOVE_SEGMENT_FIELDS;
                if (!stepper.loaded)
                {
                    if (stepper.segment == stepper.segment_end)
                    {
                        break;
                    }
                    motion::Segment segment{};
                    segment.start_tick = stepper.segment_tick;
                    segment.ticks = message.values[first].bits;
                    segment.start_position = stepper.position;
                    segment.end_position = stepper.position + static_cast<std::int64_t>(message.values[first + 1].bits);
                    segment.start_velocity = stepper.velocity;
                    segment.end_velocity =
                        static_cast<motion::Real>(static_cast<std::int64_t>(message.values[first + 2].bits)) / ticks_per_second;
                    stepper.generator.start(segment);
                    stepper.loaded = true;
                }
                if (!stepper.generator.fill(stepper.queue, until))
                {
                    break;
                }
                // The segment's steps are all calculated: the next one starts where it ended.
                stepper.loaded = false;
                stepper.position += static_cast<std::int64_t>(message.values[first + 1].bits);
                stepper.velocity =
                    static_cast<motion::Real>(static_cast<std::int64_t>(message.values[first + 2].bits)) / ticks_per_second;
                stepper.segment_tick += message.values[first].bits;
                ++stepper.segment;
            }
        }
    }

    bool Firmware::motion_done() const
    {
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            const Stepper& stepper = steppers_[index];
            if ((move_steppers_ & (std::uint64_t{1} << index)) != 0 && (stepper.loaded || stepper.segment != stepper.segment_end))
            {
                return false;
            }
        }
        return true;
    }

    void Firmware::drain_steps(std::uint64_t now)
    {
        for (Stepper& stepper : steppers_)
        {
            while (stepper.configured && !stepper.queue.empty() && stepper.queue.front().tick <= now)
            {
                const motion::Step& step = stepper.queue.front();
                hal::step(stepper.step_pin, stepper.dir_pin, step.forward != stepper.invert_dir, step.tick);
                stepper.microstep += step.forward ? 1 : -1;
                stepper.queue.pop();
            }
        }
    }

    void Firmware::stop_motion()
    {
        // Steps not made yet are dropped: each stepper stays on the microstep it reached, at rest.
        // (The stop tail comes in stage 5 part 3.)
        move_steppers_ = 0;
        for (Stepper& stepper : steppers_)
        {
            stepper.queue.clear();
            stepper.generator.reset(stepper.microstep);
            stepper.position = stepper.microstep * motion::SUBSTEPS_PER_MICROSTEP;
            stepper.velocity = 0;
            stepper.loaded = false;
        }
    }

    void Firmware::forget_steppers()
    {
        move_steppers_ = 0;
        for (Stepper& stepper : steppers_)
        {
            stepper.configured = false;
            stepper.enabled = false;
            stepper.enable_pin = NO_PIN;
            stepper.position = 0;
            stepper.velocity = 0;
            stepper.microstep = 0;
            stepper.queue.clear();
            stepper.generator.reset(0);
            stepper.loaded = false;
        }
    }

    void Firmware::cancel_from(std::uint16_t first, std::uint16_t end)
    {
        // Command numbers wrap, so "first <= number < end" is measured from first.
        const auto span = static_cast<std::uint16_t>(end - first);
        const auto cancelled = [first, span](std::uint16_t number)
            { return static_cast<std::uint16_t>(number - first) < span; };

        // Buffered commands are in number order, so the cancelled ones are at the back.
        while (command_count_ > 0)
        {
            const BufferedCommand& back = commands_[(command_head_ + command_count_ - 1) % MAX_BUFFERED_COMMANDS];
            if (!cancelled(back.number))
            {
                break;
            }
            bytes_used_ -= back.length;
            free_bytes(back.length);
            --command_count_;
        }

        // Only reached if every buffered command was cancelled, so the active command's bytes are the only ones left.
        if (has_active_ && cancelled(active_.command.number))
        {
            const std::uint64_t now = hal::ticks();
            bytes_head_ = (bytes_head_ + active_.command.length) % COMMAND_BUFFER_BYTES;
            bytes_used_ -= active_.command.length;
            free_bytes(active_.command.length);
            release_active();
            last_finished_at_ = now;
        }

        // The rest are dropped as they arrive. Every number up to end - 1 has arrived once the next one is end.
        const auto still_to_arrive = static_cast<std::uint16_t>(end - static_cast<std::uint16_t>(queued_received_));
        cancelling_ = still_to_arrive != 0 && still_to_arrive <= span;
        cancel_end_ = end;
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
        // A scheduled command starts exactly when it was due, however late the poll is, so motion and the commands
        // after it don't drift.
        std::uint64_t start = now;
        if (!hold_)
        {
            if (front.mode == TimingMode::AT_CLOCK)
            {
                const double late = (virtual_ticks_ - static_cast<double>(front.timing)) / static_cast<double>(time_scale_);
                const auto late_ticks = static_cast<std::uint64_t>(late > 0 ? late : 0);
                start = now - (late_ticks < now - last_finished_at_ ? late_ticks : now - last_finished_at_);
            }
            else
            {
                start = last_finished_at_ + front.timing;
            }
        }
        active_.started_at = start;
        active_.ends_at = start;
        active_.output_high = false;
        bool invalid = false;

        const protocol::Message& message = active_.message;
        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::BLINK_PIN:
            active_.ends_at = start + message.values[1].bits *
                (microseconds_to_ticks(message.values[2].bits) + microseconds_to_ticks(message.values[3].bits));
            break;
        case MessageCode::WAIT_FOR_TEMP:
            active_.ends_at = start + milliseconds_to_ticks(message.values[3].bits);
            break;
        case MessageCode::MOVE_INTO_ENDSTOPS:
            active_.ends_at = start + milliseconds_to_ticks(message.values[0].bits);
            break;
        case MessageCode::MOVE:
            if (!move_is_valid(message))
            {
                invalid = true;
                break;
            }
            start_move(message, start);
            active_.ends_at = start + message.values[MOVE_DURATION].bits;
            break;
        case MessageCode::CONFIG_STEPPER:
            configure_stepper(message);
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
        if (invalid)
        {
            // A MOVE that doesn't match the board's steppers would lose track of their positions: stop.
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            report_stop(RUN_STATE::FAULTED);
        }
        return true;
    }

    bool Firmware::step_active(std::uint64_t now)
    {
        bool done = false;
        COMMAND_STATUS status = COMMAND_STATUS::SUCCESS;
        std::array<std::uint8_t, packing::MAX_MESSAGE_LENGTH> data{};
        const std::size_t length = conditional_result(now, done, status, data);
        const auto code = static_cast<MessageCode>(active_.message.definition->code);
        const bool conditional = code == MessageCode::MOVE_INTO_ENDSTOPS || code == MessageCode::WAIT_FOR_TEMP;
        if (!conditional)
        {
            done = now >= active_.ends_at && (code != MessageCode::MOVE || motion_done());
        }
        if (code == MessageCode::BLINK_PIN && !done)
        {
            drive_blink(now);
        }
        if (!done)
        {
            return false;
        }
        // A scheduled command ends exactly when planned, so the next AFTER_PREVIOUS command doesn't drift.
        const std::uint64_t finished_at = conditional ? now : active_.ends_at;
        return finish_active(finished_at, status, std::span<const std::uint8_t>(data.data(), length), conditional);
    }

    void Firmware::drive_blink(std::uint64_t now)
    {
        // High for high_time, then low for low_time, blink_count times; finishing leaves the pin low.
        const protocol::Message& message = active_.message;
        const std::uint64_t high = microseconds_to_ticks(message.values[2].bits);
        const std::uint64_t period = high + microseconds_to_ticks(message.values[3].bits);
        const bool level = period > 0 && (now - active_.started_at) % period < high;
        if (level != active_.output_high)
        {
            active_.output_high = level;
            hal::write_digital(static_cast<std::uint8_t>(message.values[0].bits), level);
        }
    }

    void Firmware::release_active()
    {
        // An output the command drove high is left low, whether it finished or was discarded.
        if (has_active_ && active_.output_high)
        {
            active_.output_high = false;
            hal::write_digital(static_cast<std::uint8_t>(active_.message.values[0].bits), false);
        }
        has_active_ = false;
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
        const BufferedCommand& command = active_.command;
        // A conditional command's result must reach the host before PROGRESS says it finished.
        if (conditional && !send(MessageCode::COMMAND_RESULT, {value(command.number), value(static_cast<std::uint8_t>(status)),
                value(now), RawValue{0, data.data(), data.size()}}))
        {
            return false;
        }

        bytes_head_ = (bytes_head_ + command.length) % COMMAND_BUFFER_BYTES;
        bytes_used_ -= command.length;
        free_bytes(command.length);
        any_finished_ = true;
        last_finished_ = command.number;
        last_finished_tick_ = now;
        last_finished_at_ = now;
        move_steppers_ = 0;
        release_active();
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

    void Firmware::free_bytes(std::size_t bytes)
    {
        if (bytes > 0)
        {
            bytes_freed_ += static_cast<std::uint32_t>(bytes);
            progress_dirty_ = true;
        }
    }

    void Firmware::send_identity()
    {
        // Sent piece by piece as the link has room, so a long pin list never blocks anything else.
        const std::span<const hal::PinInfo> pins = hal::pins();
        if (identity_pending_)
        {
            const char* name = hal::board_name();
            const std::size_t name_length = std::strlen(name) < MAX_BOARD_NAME_LENGTH ? std::strlen(name) : MAX_BOARD_NAME_LENGTH;
            std::array<std::uint8_t, MAX_UNIQUE_ID_LENGTH> id{};
            const std::size_t id_length = hal::unique_id(id);
            if (!send(MessageCode::IDENTIFY_RESPONSE, {value(FIRMWARE_VERSION), value(protocol::schema_hash()),
                    value(restart_id_), value(hal::ticks_per_second()), value(COMMAND_BUFFER_BYTES), value(pins.size()),
                    RawValue{0, reinterpret_cast<const std::uint8_t*>(name), name_length},
                    RawValue{0, id.data(), id_length < id.size() ? id_length : id.size()}}))
            {
                return;
            }
            identity_pending_ = false;
        }

        while (next_listed_pin_ < pins.size())
        {
            // As many pins as fit in one message (at most the REPEAT's 8).
            constexpr std::size_t MAX_PINS = 8;
            std::size_t count = pins.size() - next_listed_pin_ < MAX_PINS ? pins.size() - next_listed_pin_ : MAX_PINS;
            std::array<std::uint8_t, packing::MAX_MESSAGE_LENGTH> message{};
            protocol::CodecResult encoded{};
            for (; count > 0; --count)
            {
                std::array<RawValue, 2 + 2 * MAX_PINS> values{};
                values[0] = value(next_listed_pin_);
                values[1] = value(count);
                for (std::size_t i = 0; i < count; ++i)
                {
                    const hal::PinInfo& pin = pins[next_listed_pin_ + i];
                    values[2 + 2 * i] = RawValue{0, reinterpret_cast<const std::uint8_t*>(pin.name), std::strlen(pin.name)};
                    values[3 + 2 * i] = value(pin.capabilities);
                }
                encoded = protocol::encode(MessageCode::PIN_LIST, std::span<const RawValue>(values.data(), 2 + 2 * count), message);
                if (encoded.error == protocol::Error::None)
                {
                    break;
                }
            }
            if (count == 0)
            {
                // A pin name too long for a message: skip it rather than stall (the host sees the list is short).
                ++next_listed_pin_;
                continue;
            }
            if (!tx_packer_.fits(encoded.length) && !flush_packer())
            {
                return;
            }
            tx_packer_.add(std::span<const std::uint8_t>(message.data(), encoded.length));
            next_listed_pin_ += count;
        }
    }

    void Firmware::send_progress(std::uint64_t now)
    {
        if (send(MessageCode::PROGRESS, {value(any_finished_ ? 1 : 0), value(last_finished_), value(last_finished_tick_),
                value(bytes_freed_)}))
        {
            progress_dirty_ = false;
            last_progress_at_ = now;
        }
    }

    bool Firmware::send_status()
    {
        // The host reads the status after the progress before it.
        if (progress_dirty_)
        {
            send_progress(hal::ticks());
        }
        return send(MessageCode::STATUS_REPORT,
            {value(static_cast<std::uint8_t>(run_state_)), value(any_finished_ ? 1 : 0), value(last_finished_)});
    }

    void Firmware::send_faults()
    {
        // In order, as the link has room; the FAULTED status follows them, so the host knows why before it sees it.
        std::size_t sent = 0;
        while (sent < pending_fault_count_)
        {
            const PendingFault& fault = pending_faults_[sent];
            if (!send(MessageCode::FAULT_REPORT, {value(static_cast<std::uint8_t>(fault.code)), value(fault.entity),
                    value(fault.tick), value(static_cast<std::uint64_t>(fault.detail))}))
            {
                break;
            }
            ++sent;
        }
        for (std::size_t i = sent; i < pending_fault_count_; ++i)
        {
            pending_faults_[i - sent] = pending_faults_[i];
        }
        pending_fault_count_ -= sent;
        if (pending_fault_count_ == 0 && fault_status_pending_ && send_status())
        {
            fault_status_pending_ = false;
        }
    }

    void Firmware::send_error(BOARD_ERROR code, std::uint32_t line)
    {
        send(MessageCode::ERROR, {value(static_cast<std::uint8_t>(code)), value(line),
            RawValue{0, reinterpret_cast<const std::uint8_t*>(FILE_NAME), sizeof(FILE_NAME) - 1}});
    }

    bool Firmware::send(MessageCode code, std::initializer_list<RawValue> values)
    {
        std::array<std::uint8_t, packing::MAX_MESSAGE_LENGTH> message{};
        const protocol::CodecResult encoded =
            protocol::encode(code, std::span<const RawValue>(values.begin(), values.size()), message);
        if (encoded.error != protocol::Error::None)
        {
            return false;
        }
        if (!tx_packer_.fits(encoded.length) && !flush_packer())
        {
            return false;
        }
        return tx_packer_.add(std::span<const std::uint8_t>(message.data(), encoded.length));
    }

    bool Firmware::flush_packer()
    {
        if (tx_packer_.empty())
        {
            return true;
        }
        if (!link_.queue(tx_packer_.payload(), false))
        {
            return false;
        }
        tx_packer_.clear();
        return true;
    }

    void Firmware::transmit(std::uint64_t now)
    {
        flush_packer();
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
