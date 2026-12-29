#include "epsilon/firmware.hpp"

#include <algorithm>
#include <bit>
#include <cmath>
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

        /// Values per MOVE_INTO_ENDSTOPS entry, where the entries start, and each value's place in an entry.
        constexpr std::size_t ENDSTOP_FIELDS = 6;
        constexpr std::size_t FIRST_ENDSTOP = 2;
        constexpr std::size_t ENDSTOP_PIN = 0;
        constexpr std::size_t ENDSTOP_INVERTED = 1;
        constexpr std::size_t ENDSTOP_DEBOUNCE = 2;
        constexpr std::size_t ENDSTOP_STEPPER = 3;
        constexpr std::size_t ENDSTOP_SPEED = 4;
        constexpr std::size_t ENDSTOP_ACCELERATION = 5;

        /// PROBE's values before its steppers, values per stepper entry, where the entries start, and each value's place.
        constexpr std::size_t PROBE_TIMEOUT = 0;
        constexpr std::size_t PROBE_PIN = 1;
        constexpr std::size_t PROBE_INVERTED = 2;
        constexpr std::size_t PROBE_DEBOUNCE = 3;
        constexpr std::size_t PROBE_STEPPER_COUNT = 4;
        constexpr std::size_t PROBE_FIELDS = 3;
        constexpr std::size_t FIRST_PROBE_STEPPER = 5;
        constexpr std::size_t PROBE_STEPPER = 0;
        constexpr std::size_t PROBE_SPEED = 1;
        constexpr std::size_t PROBE_ACCELERATION = 2;

        /// MOVE_INTO_ENDSTOPS's stepper when the endstop only needs waiting for.
        constexpr std::uint8_t NO_STEPPER = 255;

        /// A homing stepper's curve at full speed is made of segments this long, in microseconds.
        constexpr std::uint64_t HOMING_SEGMENT_US = 10'000;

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
        forget_thermal();
        load_settings();
        next_sample_at_ = now;
        last_control_at_ = now;
        last_report_at_ = now;
        rest_report_pending_ = false;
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
        service_thermal(now);
        if (rest_report_pending_ && !tails_running())
        {
            send_status();
        }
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
            active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::PROBE) ||
            active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::WAIT_FOR_TEMP);
        return finish_active(virtual_now(), COMMAND_STATUS::SUCCESS, std::span<const std::uint8_t>(data.data(), length),
            conditional);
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

    void Firmware::inject_immediate(std::span<const std::uint8_t> message)
    {
        link::Delivery delivery{};
        delivery.unsequenced = true;
        handle_immediate(message, delivery, hal::ticks());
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
            emergency_stop(&delivery);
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
            keep_fans();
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
        case MessageCode::BABYSTEP:
            babystep(static_cast<std::uint8_t>(message.values[0].bits), static_cast<std::int64_t>(message.values[1].bits));
            break;
        case MessageCode::SET_PIN_OUTPUT:
            // Digital outputs only for now: a duty cycle of half or more drives the pin high. The host only sends
            // this for live adjustable outputs, and the port leaves step pins and driver UART pins alone.
            release_pin(static_cast<std::uint8_t>(message.values[0].bits));
            hal::write_digital(static_cast<std::uint8_t>(message.values[0].bits),
                std::bit_cast<float>(static_cast<std::uint32_t>(message.values[1].bits)) >= 0.5f);
            break;
        case MessageCode::SET_TEMPERATURE_OFFSET:
        {
            Heater* heater = find_heater(message.values[0].bits);
            if (heater == nullptr)
            {
                send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
                break;
            }
            heater->offset = static_cast<double>(static_cast<std::int64_t>(message.values[1].bits)) / 1000.0;
            heater->max_target = static_cast<double>(message.values[2].bits) / 1000.0;
            apply_target(*heater);
            break;
        }
        default:
            break;
        }
    }

    void Firmware::emergency_stop(const link::Delivery* clearing)
    {
        clear_queue(clearing);
        turn_heaters_off();
        disable_motors();
        run_state_ = RUN_STATE::EMERGENCY_STOPPED;
        send_status();
    }

    void Firmware::clear_queue(const link::Delivery* clearing)
    {
        const std::uint64_t now = hal::ticks();
        // Discarded commands (the active one included) leave the buffer too; a command still arriving is dropped
        // when its last part comes.
        free_bytes(bytes_used_);
        assembly_drop_ = assembly_drop_ || assembly_length_ > 0;
        // Stops the steppers (at once or with the stop tail) and returns the virtual clock to the real one.
        stop_motion(now);
        release_active();
        bytes_head_ = 0;
        bytes_used_ = 0;
        command_head_ = 0;
        command_count_ = 0;
        last_finished_at_ = virtual_now();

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
        // Offsets stay: they apply again when a target is next set.
        for (Heater& heater : heaters_)
        {
            if (!heater.configured)
            {
                continue;
            }
            heater.requested = 0;
            heater.controller.set_target(0);
            heater.power = 0;
            heater.output_high = false;
            hal::write_digital(heater.pin, false);
        }
    }

    void Firmware::forget_thermal()
    {
        for (Heater& heater : heaters_)
        {
            if (heater.configured)
            {
                hal::write_digital(heater.pin, false);
            }
            heater = Heater{};
        }
        for (Thermometer& thermometer : thermometers_)
        {
            thermometer = Thermometer{};
        }
        for (TemperatureFan& fan : fans_)
        {
            if (fan.configured)
            {
                drop_fan(fan);
            }
        }
        settings_pending_ = false;
    }

    const thermal::Thermistor* Firmware::thermistor(std::uint8_t pin) const
    {
        for (const Thermometer& thermometer : thermometers_)
        {
            if (thermometer.configured && thermometer.pin == pin)
            {
                return &thermometer.model;
            }
        }
        return nullptr;
    }

    double Firmware::heater_power(std::uint32_t controller_id) const
    {
        for (const Heater& heater : heaters_)
        {
            if (heater.configured && heater.id == controller_id)
            {
                return heater.power;
            }
        }
        return 0;
    }

    Firmware::Thermometer* Firmware::find_thermometer(std::uint8_t pin)
    {
        for (Thermometer& thermometer : thermometers_)
        {
            if (thermometer.configured && thermometer.pin == pin)
            {
                return &thermometer;
            }
        }
        return nullptr;
    }

    Firmware::Heater* Firmware::find_heater(std::uint64_t id)
    {
        for (Heater& heater : heaters_)
        {
            if (heater.configured && heater.id == id)
            {
                return &heater;
            }
        }
        return nullptr;
    }

    bool Firmware::configure_thermistor(const protocol::Message& message)
    {
        const auto pin = static_cast<std::uint8_t>(message.values[0].bits);
        const auto as_float = [&message](std::size_t index)
        {
            return static_cast<double>(std::bit_cast<float>(static_cast<std::uint32_t>(message.values[index].bits)));
        };
        const thermal::Thermistor model{as_float(1), as_float(2), as_float(3), as_float(4)};
        if (pin >= hal::pins().size() || (hal::pins()[pin].capabilities & hal::ANALOG_INPUT) == 0 || !(model.pullup > 0) ||
            model.b == 0)
        {
            return false;
        }
        Thermometer* thermometer = find_thermometer(pin);
        if (thermometer == nullptr)
        {
            thermometer = free_thermometer();
            if (thermometer == nullptr)
            {
                return false;
            }
        }
        // The same thermistor set up again keeps its reading, so the fans reading it don't wait for a new one.
        const bool same = thermometer->configured && thermometer->model.pullup == model.pullup &&
            thermometer->model.a == model.a && thermometer->model.b == model.b && thermometer->model.c == model.c;
        if (!same)
        {
            *thermometer = Thermometer{};
        }
        thermometer->configured = true;
        thermometer->confirmed = true;
        thermometer->pin = pin;
        thermometer->model = model;
        settings_changed();
        return true;
    }

    Firmware::Thermometer* Firmware::free_thermometer()
    {
        const auto free = std::find_if(thermometers_.begin(), thermometers_.end(),
            [](const Thermometer& slot) { return !slot.configured; });
        if (free != thermometers_.end())
        {
            return &*free;
        }
        const auto kept = std::find_if(thermometers_.begin(), thermometers_.end(),
            [](const Thermometer& slot) { return !slot.confirmed; });
        if (kept == thermometers_.end())
        {
            return nullptr;
        }
        for (TemperatureFan& fan : fans_)
        {
            if (fan.configured && fan.thermometer_pin == kept->pin)
            {
                drop_fan(fan);
            }
        }
        *kept = Thermometer{};
        return &*kept;
    }

    bool Firmware::configure_temperature_fan(const protocol::Message& message)
    {
        const auto pin = static_cast<std::uint8_t>(message.values[0].bits);
        const auto thermometer_pin = static_cast<std::uint8_t>(message.values[1].bits);
        const bool inverted = message.values[2].bits != 0;
        const std::uint64_t on_millikelvin = message.values[3].bits;
        const std::uint64_t hysteresis_millikelvin = message.values[4].bits;
        if (pin >= hal::pins().size() || (hal::pins()[pin].capabilities & hal::DIGITAL_OUTPUT) == 0 ||
            find_thermometer(thermometer_pin) == nullptr || on_millikelvin == 0 || on_millikelvin > 0xFFFF'FFFFu ||
            hysteresis_millikelvin >= on_millikelvin)
        {
            return false;
        }
        for (const Heater& heater : heaters_)
        {
            if (heater.configured && heater.pin == pin)
            {
                return false;
            }
        }
        TemperatureFan* fan = find_fan(pin);
        if (fan == nullptr)
        {
            auto free = std::find_if(fans_.begin(), fans_.end(), [](const TemperatureFan& slot) { return !slot.configured; });
            if (free == fans_.end())
            {
                free = std::find_if(fans_.begin(), fans_.end(), [](const TemperatureFan& slot) { return !slot.confirmed; });
                if (free == fans_.end())
                {
                    return false;
                }
                drop_fan(*free);
            }
            fan = &*free;
        }
        else if (fan->inverted != inverted)
        {
            // Driven again from scratch with the new polarity.
            fan->driven = false;
        }
        fan->configured = true;
        fan->confirmed = true;
        fan->pin = pin;
        fan->thermometer_pin = thermometer_pin;
        fan->inverted = inverted;
        fan->on_millikelvin = static_cast<std::uint32_t>(on_millikelvin);
        fan->hysteresis_millikelvin = static_cast<std::uint32_t>(hysteresis_millikelvin);
        settings_changed();
        return true;
    }

    Firmware::TemperatureFan* Firmware::find_fan(std::uint8_t pin)
    {
        for (TemperatureFan& fan : fans_)
        {
            if (fan.configured && fan.pin == pin)
            {
                return &fan;
            }
        }
        return nullptr;
    }

    bool Firmware::has_temperature_fan(std::uint8_t pin) const
    {
        return std::any_of(fans_.begin(), fans_.end(),
            [pin](const TemperatureFan& fan) { return fan.configured && fan.pin == pin; });
    }

    void Firmware::drop_fan(TemperatureFan& fan)
    {
        hal::write_digital(fan.pin, fan.inverted);
        fan = TemperatureFan{};
    }

    void Firmware::release_pin(std::uint8_t pin)
    {
        TemperatureFan* fan = find_fan(pin);
        if (fan != nullptr && !fan->confirmed)
        {
            // Not driven off: the host drives the pin itself now.
            *fan = TemperatureFan{};
            settings_changed();
        }
    }

    void Firmware::keep_fans()
    {
        for (Heater& heater : heaters_)
        {
            if (heater.configured)
            {
                hal::write_digital(heater.pin, false);
            }
            heater = Heater{};
        }
        for (Thermometer& thermometer : thermometers_)
        {
            const bool read_by_fan = thermometer.configured && std::any_of(fans_.begin(), fans_.end(),
                [&thermometer](const TemperatureFan& fan) { return fan.configured && fan.thermometer_pin == thermometer.pin; });
            if (read_by_fan)
            {
                thermometer.confirmed = false;
            }
            else
            {
                thermometer = Thermometer{};
            }
        }
        for (TemperatureFan& fan : fans_)
        {
            fan.confirmed = false;
        }
        settings_changed();
    }

    void Firmware::load_settings()
    {
        saved_settings_length_ = hal::load_settings(saved_settings_);
        if (saved_settings_length_ > saved_settings_.size())
        {
            saved_settings_length_ = 0;
        }
        settings::Settings saved{};
        if (!settings::decode(std::span<const std::uint8_t>(saved_settings_.data(), saved_settings_length_), saved))
        {
            return;
        }
        for (std::size_t index = 0; index < saved.thermistor_count; ++index)
        {
            const settings::SavedThermistor& entry = saved.thermistors[index];
            if (entry.pin >= hal::pins().size() || (hal::pins()[entry.pin].capabilities & hal::ANALOG_INPUT) == 0 ||
                find_thermometer(entry.pin) != nullptr)
            {
                continue;
            }
            Thermometer* thermometer = free_thermometer();
            if (thermometer == nullptr)
            {
                break;
            }
            thermometer->configured = true;
            thermometer->pin = entry.pin;
            thermometer->model = entry.model;
        }
        for (std::size_t index = 0; index < saved.fan_count && index < fans_.size(); ++index)
        {
            const settings::SavedFan& entry = saved.fans[index];
            if (entry.pin >= hal::pins().size() || (hal::pins()[entry.pin].capabilities & hal::DIGITAL_OUTPUT) == 0 ||
                find_thermometer(entry.thermometer_pin) == nullptr || find_fan(entry.pin) != nullptr)
            {
                continue;
            }
            TemperatureFan& fan = fans_[index];
            fan.configured = true;
            fan.pin = entry.pin;
            fan.thermometer_pin = entry.thermometer_pin;
            fan.inverted = entry.inverted;
            fan.on_millikelvin = entry.on_millikelvin;
            fan.hysteresis_millikelvin = entry.hysteresis_millikelvin;
        }
        // Without a host nothing settles: the saved fans run until a host has set the board up again.
        settings_pending_ = false;
    }

    void Firmware::settings_changed()
    {
        settings_pending_ = true;
        settings_changed_at_ = hal::ticks();
    }

    void Firmware::settle_settings(std::uint64_t now)
    {
        if (!settings_pending_ || now - settings_changed_at_ < milliseconds_to_ticks(SETTINGS_SAVE_DELAY_MS) || !at_rest())
        {
            return;
        }
        settings_pending_ = false;

        // What the host didn't set up again since RESET is no longer part of the machine.
        for (TemperatureFan& fan : fans_)
        {
            if (fan.configured && !fan.confirmed)
            {
                drop_fan(fan);
            }
        }
        settings::Settings settings{};
        for (Thermometer& thermometer : thermometers_)
        {
            if (!thermometer.configured)
            {
                continue;
            }
            const bool read_by_fan = std::any_of(fans_.begin(), fans_.end(),
                [&thermometer](const TemperatureFan& fan) { return fan.configured && fan.thermometer_pin == thermometer.pin; });
            if (!read_by_fan)
            {
                if (!thermometer.confirmed)
                {
                    thermometer = Thermometer{};
                }
                continue;
            }
            settings.thermistors[settings.thermistor_count++] = settings::SavedThermistor{thermometer.pin, thermometer.model};
        }
        for (const TemperatureFan& fan : fans_)
        {
            if (fan.configured)
            {
                settings.fans[settings.fan_count++] = settings::SavedFan{fan.pin, fan.thermometer_pin, fan.inverted,
                    fan.on_millikelvin, fan.hysteresis_millikelvin};
            }
        }

        std::array<std::uint8_t, settings::MAX_BYTES> bytes{};
        std::size_t length = settings::encode(settings, bytes);
        // Nothing to run from power-up saves as nothing, so a board that never had fans never writes its flash.
        if (settings.fan_count == 0)
        {
            settings::Settings saved{};
            if (!settings::decode(std::span<const std::uint8_t>(saved_settings_.data(), saved_settings_length_), saved) ||
                saved.fan_count == 0)
            {
                return;
            }
        }
        if (length == 0 || (length == saved_settings_length_ && std::equal(bytes.begin(), bytes.begin() + length, saved_settings_.begin())))
        {
            return;
        }
        if (hal::save_settings(std::span<const std::uint8_t>(bytes.data(), length)))
        {
            saved_settings_ = bytes;
            saved_settings_length_ = length;
        }
    }

    bool Firmware::at_rest() const
    {
        if (move_steppers_ != 0)
        {
            return false;
        }
        for (const Stepper& stepper : steppers_)
        {
            if (stepper.tail || stepper.homing || stepper.offset_pending != 0 || stepper.ramp_next < stepper.ramp_count)
            {
                return false;
            }
        }
        return true;
    }

    void Firmware::control_fans()
    {
        for (TemperatureFan& fan : fans_)
        {
            if (!fan.configured)
            {
                continue;
            }
            const Thermometer* thermometer = find_thermometer(fan.thermometer_pin);
            if (thermometer == nullptr || !thermometer->read)
            {
                continue;
            }
            const bool on = thermal::fan_on(fan.on, thermometer->kelvin, static_cast<double>(fan.on_millikelvin) / 1000.0,
                static_cast<double>(fan.hysteresis_millikelvin) / 1000.0);
            if (on != fan.on || !fan.driven)
            {
                fan.on = on;
                fan.driven = true;
                hal::write_digital(fan.pin, on != fan.inverted);
            }
        }
    }

    bool Firmware::configure_heater(const protocol::Message& message)
    {
        const std::uint64_t id = message.values[0].bits;
        const auto pin = static_cast<std::uint8_t>(message.values[1].bits);
        const auto thermometer_pin = static_cast<std::uint8_t>(message.values[2].bits);
        const auto as_float = [&message](std::size_t index)
        {
            return static_cast<double>(std::bit_cast<float>(static_cast<std::uint32_t>(message.values[index].bits)));
        };
        const auto milli = [&message](std::size_t index) { return static_cast<double>(message.values[index].bits) / 1000.0; };
        thermal::ControllerConfig config{};
        config.kp = as_float(3);
        config.ki = as_float(4);
        config.kd = as_float(5);
        config.max_power = as_float(6);
        config.min_temp = milli(8);
        config.max_temp = milli(9);
        config.max_target = milli(10);
        config.hysteresis = milli(11);
        config.max_error = static_cast<double>(message.values[12].bits);
        config.gain_time = milli(13);
        config.heating_gain = milli(14);
        const std::uint64_t pwm_period = microseconds_to_ticks(message.values[7].bits);
        if (id > 0xFFFF'FFFFu || pin >= hal::pins().size() || (hal::pins()[pin].capabilities & hal::DIGITAL_OUTPUT) == 0 ||
            find_thermometer(thermometer_pin) == nullptr || !(config.kp >= 0) || !(config.ki >= 0) || !(config.kd >= 0) ||
            !(config.max_power > 0) || config.max_power > 1 || pwm_period == 0 || config.max_temp <= config.min_temp)
        {
            return false;
        }
        release_pin(pin);
        if (find_fan(pin) != nullptr)
        {
            return false;
        }
        Heater* heater = find_heater(id);
        if (heater == nullptr)
        {
            const auto free = std::find_if(heaters_.begin(), heaters_.end(), [](const Heater& slot) { return !slot.configured; });
            if (free == heaters_.end())
            {
                return false;
            }
            heater = &*free;
        }
        else
        {
            hal::write_digital(heater->pin, false);
        }
        *heater = Heater{};
        heater->configured = true;
        heater->id = static_cast<std::uint32_t>(id);
        heater->pin = pin;
        heater->thermometer_pin = thermometer_pin;
        heater->controller.configure(config);
        heater->max_target = config.max_target;
        heater->pwm_period = pwm_period;
        hal::write_digital(pin, false);
        return true;
    }

    void Firmware::apply_target(Heater& heater)
    {
        // The offset only applies while the heater is on.
        heater.controller.set_target(heater.requested > 0 ? std::min(heater.requested + heater.offset, heater.max_target) : 0.0);
    }

    void Firmware::service_thermal(std::uint64_t now)
    {
        if (now >= next_sample_at_)
        {
            next_sample_at_ = now + microseconds_to_ticks(THERMISTOR_SAMPLE_US);
            for (Thermometer& thermometer : thermometers_)
            {
                if (thermometer.configured)
                {
                    thermometer.sum += hal::read_analog(thermometer.pin);
                    ++thermometer.samples;
                }
            }
        }
        if (now - last_control_at_ >= milliseconds_to_ticks(HEATER_CONTROL_MS))
        {
            control_heaters(now);
        }
        drive_heaters(now);
        settle_settings(now);
        if (now - last_report_at_ >= milliseconds_to_ticks(TEMPERATURE_REPORT_MS))
        {
            send_temperatures(now);
        }
    }

    void Firmware::control_heaters(std::uint64_t now)
    {
        const double dt = static_cast<double>(now - last_control_at_) / static_cast<double>(hal::ticks_per_second());
        last_control_at_ = now;
        for (Thermometer& thermometer : thermometers_)
        {
            if (thermometer.configured && thermometer.samples > 0)
            {
                const double average = static_cast<double>(thermometer.sum) / static_cast<double>(thermometer.samples);
                thermometer.kelvin = thermal::temperature(thermometer.model, average / 65535.0);
                thermometer.read = true;
                thermometer.sum = 0;
                thermometer.samples = 0;
            }
        }
        // Fans first: a heater that faults returns early.
        control_fans();

        for (Heater& heater : heaters_)
        {
            if (!heater.configured)
            {
                continue;
            }
            const Thermometer* thermometer = find_thermometer(heater.thermometer_pin);
            if (thermometer == nullptr || !thermometer->read)
            {
                heater.power = 0;
                continue;
            }
            const thermal::ControllerConfig& config = heater.controller.config();
            const double kelvin = thermometer->kelvin;
            const bool on = heater.controller.target() > 0;
            // A faulted board has already turned its heaters off; it faults again only once cleared.
            if (run_state_ != RUN_STATE::FAULTED)
            {
                const auto detail = static_cast<std::int64_t>(std::llround(kelvin * 1000.0));
                if (kelvin > config.max_temp)
                {
                    report_fault(protocol::FAULT::HEATER_RUNAWAY, heater.id, detail);
                    return;
                }
                if (on && kelvin < config.min_temp)
                {
                    report_fault(protocol::FAULT::THERMISTOR_OPEN, heater.thermometer_pin, detail);
                    return;
                }
            }
            if (!on || kelvin <= 0)
            {
                heater.power = 0;
                continue;
            }
            thermal::Verdict verdict = thermal::Verdict::OK;
            heater.power = heater.controller.update(kelvin, dt, verdict);
            if (verdict != thermal::Verdict::OK && run_state_ != RUN_STATE::FAULTED)
            {
                report_fault(verdict == thermal::Verdict::RUNAWAY ? protocol::FAULT::HEATER_RUNAWAY
                                                                   : protocol::FAULT::HEATER_UNREACHABLE,
                    heater.id, static_cast<std::int64_t>(std::llround(kelvin * 1000.0)));
                return;
            }
        }
    }

    void Firmware::drive_heaters(std::uint64_t now)
    {
        // Software PWM: each heater is on for its power's share of every PWM period.
        for (Heater& heater : heaters_)
        {
            if (!heater.configured)
            {
                continue;
            }
            const auto on_ticks = static_cast<std::uint64_t>(heater.power * static_cast<double>(heater.pwm_period));
            const bool high = heater.power > 0 && now % heater.pwm_period < on_ticks;
            if (high != heater.output_high)
            {
                heater.output_high = high;
                hal::write_digital(heater.pin, high);
            }
        }
    }

    void Firmware::send_temperatures(std::uint64_t now)
    {
        std::array<RawValue, protocol::MAX_VALUES> values{};
        std::size_t count = 0;
        std::size_t thermometer_count = 0;
        values[count++] = value(0);
        for (const Thermometer& thermometer : thermometers_)
        {
            if (thermometer.configured)
            {
                values[count++] = value(thermometer.pin);
                values[count++] = value(thermometer.read ? static_cast<std::uint64_t>(std::llround(thermometer.kelvin * 1000.0)) : 0);
                ++thermometer_count;
            }
        }
        values[0] = value(thermometer_count);
        const std::size_t heater_count_index = count++;
        std::size_t heater_count = 0;
        for (const Heater& heater : heaters_)
        {
            if (heater.configured)
            {
                values[count++] = value(heater.id);
                values[count++] = value(static_cast<std::uint64_t>(std::llround(std::clamp(heater.power, 0.0, 1.0) * 255.0)));
                ++heater_count;
            }
        }
        values[heater_count_index] = value(heater_count);
        // Retried on the next poll if it doesn't fit yet.
        if (thermometer_count + heater_count == 0 ||
            send(MessageCode::TEMPERATURES, std::span<const RawValue>(values.data(), count)))
        {
            last_report_at_ = now;
        }
    }

    void Firmware::disable_motors()
    {
        // A disabled driver can't follow a stop tail or a babystep.
        halt_motion();
        for (Stepper& stepper : steppers_)
        {
            if (stepper.configured)
            {
                enable_stepper(stepper, false);
            }
        }
    }

    bool Firmware::configure_tmc_uart(const protocol::Message& message)
    {
        const std::size_t index = static_cast<std::size_t>(message.values[0].bits);
        const auto tx_pin = static_cast<std::uint8_t>(message.values[1].bits);
        const auto rx_pin = static_cast<std::uint8_t>(message.values[2].bits);
        const auto baud_rate = static_cast<std::uint32_t>(message.values[4].bits);
        if (index >= MAX_STEPPERS || message.values[3].bits > 3 || baud_rate == 0 ||
            !hal::driver_uart_open(tx_pin, rx_pin, baud_rate))
        {
            return false;
        }
        Stepper& stepper = steppers_[index];
        stepper.has_uart = true;
        stepper.uart_tx_pin = tx_pin;
        stepper.uart_address = static_cast<std::uint8_t>(message.values[3].bits);
        stepper.uart_baud_rate = baud_rate;
        return true;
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
        release_pin(static_cast<std::uint8_t>(message.values[1].bits));
        release_pin(static_cast<std::uint8_t>(message.values[2].bits));
        release_pin(static_cast<std::uint8_t>(message.values[3].bits));
        stepper.position = 0;
        stepper.velocity = 0;
        stepper.microstep = 0;
        stepper.generator.reset(0);
        stepper.queue.clear();
        stepper.loaded = false;
        stepper.tail = false;
        stepper.offset_pending = 0;
        stepper.offset_position = 0;
        stepper.offset_microstep = 0;
        stepper.ramp_count = 0;
        stepper.ramp_next = 0;
        stepper.offset_generator.reset(0);
        stepper.offset_queue.clear();
        stepper.homing = false;
        const auto ticks_per_second = static_cast<motion::Real>(hal::ticks_per_second());
        stepper.instant_stop_speed = static_cast<motion::Real>(message.values[6].bits) / ticks_per_second;
        stepper.babystep_speed = static_cast<motion::Real>(message.values[7].bits) / ticks_per_second;
        stepper.babystep_acceleration =
            static_cast<motion::Real>(message.values[8].bits) / (ticks_per_second * ticks_per_second);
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

    bool Firmware::homing_is_valid(const protocol::Message& message) const
    {
        // Each entry's stepper is none, or a set-up stepper that no other entry drives, with a speed and an
        // acceleration.
        const std::uint64_t entries = message.values[1].bits;
        std::uint32_t used = 0;
        for (std::size_t i = 0; i < entries; ++i)
        {
            const std::size_t first = FIRST_ENDSTOP + i * ENDSTOP_FIELDS;
            const std::uint64_t index = message.values[first + ENDSTOP_STEPPER].bits;
            if (index == NO_STEPPER)
            {
                continue;
            }
            if (index >= MAX_STEPPERS || !steppers_[index].configured || (used & (1u << index)) != 0 ||
                message.values[first + ENDSTOP_SPEED].bits == 0 || message.values[first + ENDSTOP_ACCELERATION].bits == 0)
            {
                return false;
            }
            used |= 1u << index;
        }
        return true;
    }

    void Firmware::start_homing(const protocol::Message& message, std::uint64_t start)
    {
        // Every stepper starts; one whose endstop already reads triggered is stopped once the endstop is debounced,
        // before it has gone far, because a single reading can't be trusted.
        const std::uint64_t entries = message.values[1].bits;
        for (std::size_t i = 0; i < entries; ++i)
        {
            const std::size_t first = FIRST_ENDSTOP + i * ENDSTOP_FIELDS;
            const std::uint64_t index = message.values[first + ENDSTOP_STEPPER].bits;
            if (index == NO_STEPPER)
            {
                continue;
            }
            drive_stepper(steppers_[index], message.values[first + ENDSTOP_SPEED].bits,
                message.values[first + ENDSTOP_ACCELERATION].bits, start);
        }
    }

    void Firmware::drive_stepper(Stepper& stepper, std::uint64_t speed, std::uint64_t acceleration, std::uint64_t start)
    {
        // The stepper speeds up from rest and keeps going (service_homing) until stop_homing stops it.
        const auto ticks_per_second = static_cast<motion::Real>(hal::ticks_per_second());
        stepper.homing_start = stepper.microstep;
        if (!stepper.enabled)
        {
            enable_stepper(stepper, true);
        }
        stepper.homing = true;
        stepper.homing_cruising = false;
        stepper.homing_speed = static_cast<motion::Real>(static_cast<std::int64_t>(speed)) / ticks_per_second;
        stepper.homing_acceleration = static_cast<motion::Real>(acceleration) / (ticks_per_second * ticks_per_second);
        stepper.homing_tick = start;
    }

    bool Firmware::probe_is_valid(const protocol::Message& message) const
    {
        // At least one stepper; each a set-up stepper listed once, with a speed and an acceleration.
        const std::uint64_t entries = message.values[PROBE_STEPPER_COUNT].bits;
        std::uint32_t used = 0;
        for (std::size_t i = 0; i < entries; ++i)
        {
            const std::size_t first = FIRST_PROBE_STEPPER + i * PROBE_FIELDS;
            const std::uint64_t index = message.values[first + PROBE_STEPPER].bits;
            if (index >= MAX_STEPPERS || !steppers_[index].configured || (used & (1u << index)) != 0 ||
                message.values[first + PROBE_SPEED].bits == 0 || message.values[first + PROBE_ACCELERATION].bits == 0)
            {
                return false;
            }
            used |= 1u << index;
        }
        return entries > 0;
    }

    void Firmware::start_probe(const protocol::Message& message, std::uint64_t start)
    {
        const std::uint64_t entries = message.values[PROBE_STEPPER_COUNT].bits;
        for (std::size_t i = 0; i < entries; ++i)
        {
            const std::size_t first = FIRST_PROBE_STEPPER + i * PROBE_FIELDS;
            drive_stepper(steppers_[message.values[first + PROBE_STEPPER].bits], message.values[first + PROBE_SPEED].bits,
                message.values[first + PROBE_ACCELERATION].bits, start);
        }
    }

    bool Firmware::endstop_reads_triggered(const protocol::Message& message, std::size_t entry) const
    {
        const std::size_t first = FIRST_ENDSTOP + entry * ENDSTOP_FIELDS;
        return hal::read_digital(static_cast<std::uint8_t>(message.values[first + ENDSTOP_PIN].bits)) !=
            (message.values[first + ENDSTOP_INVERTED].bits != 0);
    }

    void Firmware::service_homing(Stepper& stepper, std::uint64_t until)
    {
        // A speed-up from rest at the homing acceleration, then segments at the homing speed until the endstop stops it.
        // Each segment starts where the last one ended (stepper.position), at the homing speed once it is reached.
        while (stepper.generator.fill(stepper.queue, until))
        {
            const motion::Real speed = stepper.homing_speed;
            motion::Segment segment{};
            segment.start_tick = stepper.homing_tick;
            segment.start_position = stepper.position;
            segment.end_velocity = speed;
            if (!stepper.homing_cruising)
            {
                const motion::Real ticks = std::fabs(speed) / stepper.homing_acceleration;
                segment.ticks = std::max<std::uint64_t>(1, static_cast<std::uint64_t>(std::llround(ticks)));
                segment.start_velocity = 0;
                stepper.homing_cruising = true;
            }
            else
            {
                segment.ticks = std::max<std::uint64_t>(1, microseconds_to_ticks(HOMING_SEGMENT_US));
                segment.start_velocity = speed;
            }
            // Speeding up covers half the distance cruising would; positions are whole substeps.
            const motion::Real average = segment.start_velocity == 0 ? speed / 2 : speed;
            segment.end_position = stepper.position + std::llround(average * static_cast<motion::Real>(segment.ticks));
            stepper.generator.start(segment);
            stepper.position = segment.end_position;
            stepper.velocity = speed;
            stepper.homing_tick += segment.ticks;
        }
    }

    void Firmware::stop_homing(Stepper& stepper)
    {
        // Stops at once: steps not handed to the port yet are dropped, so the stepper rests on the microstep it reached.
        if (!stepper.homing)
        {
            return;
        }
        stepper.homing = false;
        stepper.queue.clear();
        stepper.generator.reset(stepper.microstep);
        stepper.position = stepper.microstep * motion::SUBSTEPS_PER_MICROSTEP;
        stepper.velocity = 0;
    }

    void Firmware::stop_all_homing()
    {
        for (Stepper& stepper : steppers_)
        {
            stop_homing(stepper);
        }
    }

    void Firmware::motion_service(std::uint64_t now)
    {
        // Steps run on the virtual clock, so k slows curves, stop tails and babysteps alike.
        (void)now;
        const std::uint64_t until = virtual_now() + microseconds_to_ticks(STEP_LEAD_US) + step_lead();
        const auto ticks_per_second = static_cast<motion::Real>(hal::ticks_per_second());
        const bool moving = move_steppers_ != 0 && has_active_;
        const protocol::Message& message = active_.message;
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            Stepper& stepper = steppers_[index];
            if (!stepper.configured)
            {
                continue;
            }
            service_babysteps(stepper, until);
            if (stepper.tail)
            {
                // The tail ends once its last step is made; the stepper is then at rest on a whole microstep.
                if (stepper.generator.fill(stepper.queue, until) && stepper.queue.empty())
                {
                    stepper.tail = false;
                    stepper.position = stepper.microstep * motion::SUBSTEPS_PER_MICROSTEP;
                }
                continue;
            }
            if (stepper.homing)
            {
                service_homing(stepper, until);
                continue;
            }
            if (!moving || (move_steppers_ & (std::uint64_t{1} << index)) == 0)
            {
                continue;
            }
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

    void Firmware::service_babysteps(Stepper& stepper, std::uint64_t until)
    {
        while (true)
        {
            if (!stepper.offset_generator.fill(stepper.offset_queue, until))
            {
                return;
            }
            if (stepper.ramp_next < stepper.ramp_count)
            {
                stepper.offset_generator.start(stepper.ramp[stepper.ramp_next++]);
                continue;
            }
            if (stepper.offset_pending == 0 || stepper.babystep_speed <= 0 || stepper.babystep_acceleration <= 0)
            {
                return;
            }
            // Babysteps asked for while a ramp ran start a new ramp from rest where it ended (or now).
            std::uint64_t start = virtual_now();
            if (stepper.ramp_count > 0)
            {
                const motion::Segment& last = stepper.ramp[stepper.ramp_count - 1];
                start = std::max(start, last.start_tick + last.ticks);
            }
            stepper.offset_generator.reset(motion::microstep_of(stepper.offset_position));
            stepper.ramp_count = motion::plan_ramp(start, stepper.offset_position, stepper.offset_pending,
                stepper.babystep_speed, stepper.babystep_acceleration, stepper.ramp);
            stepper.ramp_next = 0;
            stepper.offset_position += stepper.offset_pending * motion::SUBSTEPS_PER_MICROSTEP;
            stepper.offset_pending = 0;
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

    bool Firmware::ends_moving() const
    {
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            if ((move_steppers_ & (std::uint64_t{1} << index)) != 0 && steppers_[index].velocity != 0)
            {
                return true;
            }
        }
        return false;
    }

    bool Firmware::move_follows() const
    {
        // Commands that finish at once (setting a temperature, a stepper's setup, the time scale) can run between two
        // MOVEs while the steppers keep moving; one that takes time can't.
        for (std::size_t index = 0; index < command_count_; ++index)
        {
            switch (static_cast<MessageCode>(buffer_bytes_[commands_[(command_head_ + index) % MAX_BUFFERED_COMMANDS].offset]))
            {
            case MessageCode::MOVE:
            // An emergency stop stops the motion where it is, so the motion before it doesn't run dry.
            case MessageCode::QUEUED_EMERGENCY_STOP:
                return true;
            case MessageCode::MOVE_INTO_ENDSTOPS:
            case MessageCode::PROBE:
            case MessageCode::WAIT_FOR_TEMP:
            case MessageCode::BLINK_PIN:
            case MessageCode::TMC_WRITE:
            case MessageCode::DWELL:
            case MessageCode::SET_MOTORS_ENABLED:
                return false;
            default:
                break;
            }
        }
        return false;
    }

    void Firmware::drain_steps(std::uint64_t now)
    {
        // Curve steps and babysteps are handed to the port in tick order, each once the virtual clock is within the
        // port's lead of it.
        const std::uint64_t virtual_tick = virtual_now() + step_lead();
        for (Stepper& stepper : steppers_)
        {
            while (stepper.configured)
            {
                const bool curve = !stepper.queue.empty() && stepper.queue.front().tick <= virtual_tick;
                const bool offset = !stepper.offset_queue.empty() && stepper.offset_queue.front().tick <= virtual_tick &&
                    (!curve || stepper.offset_queue.front().tick < stepper.queue.front().tick);
                if (!curve && !offset)
                {
                    break;
                }
                motion::StepQueue& queue = offset ? static_cast<motion::StepQueue&>(stepper.offset_queue) : stepper.queue;
                const motion::Step& step = queue.front();
                hal::step(stepper.step_pin, stepper.dir_pin, step.forward != stepper.invert_dir, real_tick(step.tick, now));
                (offset ? stepper.offset_microstep : stepper.microstep) += step.forward ? 1 : -1;
                queue.pop();
            }
        }
    }

    void Firmware::stop_motion(std::uint64_t now)
    {
        // Whatever is due (within the port's lead) is handed over first, so each stepper's count is where it will be when
        // the tail starts, at the end of that lead.
        drain_steps(now);
        const std::uint64_t virtual_tick = virtual_now() + step_lead();
        const std::uint64_t lead = microseconds_to_ticks(hal::step_lead_us());
        std::array<motion::Real, MAX_STEPPERS> velocities{};
        bool instant = true;
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            const Stepper& stepper = steppers_[index];
            const bool moving = stepper.configured &&
                (stepper.tail || stepper.homing || (move_steppers_ & (std::uint64_t{1} << index)) != 0);
            // In substeps per real tick: the virtual clock is about to rejoin the real one.
            velocities[index] = moving ? stepper.generator.velocity_at(virtual_tick) * time_scale_ : 0;
            instant = instant && std::fabs(velocities[index]) <= stepper.instant_stop_speed;
        }
        move_steppers_ = 0;
        reset_time_scale(now);

        // Below every stepper's instant-stop speed the steppers stop where they are. Otherwise each one slows
        // linearly to rest over the same stop tail, from the microstep it is on, so they all slow in proportion.
        const bool tail = !instant && stop_tail_ticks_ > 0;
        const auto tail_ticks = static_cast<motion::Real>(stop_tail_ticks_);
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            Stepper& stepper = steppers_[index];
            stepper.queue.clear();
            stepper.generator.reset(stepper.microstep);
            stepper.position = stepper.microstep * motion::SUBSTEPS_PER_MICROSTEP;
            stepper.velocity = 0;
            stepper.loaded = false;
            stepper.tail = false;
            stepper.homing = false;
            if (tail && velocities[index] != 0)
            {
                const motion::Real velocity = velocities[index];
                stepper.generator.start(motion::Segment{now + lead, stop_tail_ticks_, stepper.position,
                    stepper.position + std::llround(velocity * tail_ticks / 2), velocity, 0});
                stepper.tail = true;
            }
        }
    }

    void Firmware::halt_motion()
    {
        // Steps and babysteps not made yet are dropped: each stepper stays on the microstep it reached, at rest.
        move_steppers_ = 0;
        for (Stepper& stepper : steppers_)
        {
            stepper.queue.clear();
            stepper.generator.reset(stepper.microstep);
            stepper.position = stepper.microstep * motion::SUBSTEPS_PER_MICROSTEP;
            stepper.velocity = 0;
            stepper.loaded = false;
            stepper.tail = false;
            stepper.homing = false;
            stepper.offset_queue.clear();
            stepper.offset_generator.reset(stepper.offset_microstep);
            stepper.offset_position = stepper.offset_microstep * motion::SUBSTEPS_PER_MICROSTEP;
            stepper.offset_pending = 0;
            stepper.ramp_count = 0;
            stepper.ramp_next = 0;
        }
    }

    bool Firmware::tails_running() const
    {
        for (const Stepper& stepper : steppers_)
        {
            if (stepper.tail)
            {
                return true;
            }
        }
        return false;
    }

    void Firmware::run_dry()
    {
        // A MOVE ended moving with no MOVE to carry on: stop (with the stop tail) and pause, keeping positions and
        // the drivers enabled. The host latches a fault.
        if (pending_fault_count_ < pending_faults_.size())
        {
            pending_faults_[pending_fault_count_++] = PendingFault{protocol::FAULT::RAN_DRY, 0, hal::ticks(), 0};
        }
        clear_queue(nullptr);
        if (run_state_ == RUN_STATE::RUNNING)
        {
            run_state_ = RUN_STATE::PAUSED;
        }
        fault_status_pending_ = true;
        send_faults();
    }

    void Firmware::babystep(std::uint8_t index, std::int64_t microsteps)
    {
        if (index >= MAX_STEPPERS || !steppers_[index].configured)
        {
            send_error(BOARD_ERROR::INVALID_MESSAGE, __LINE__);
            return;
        }
        Stepper& stepper = steppers_[index];
        if (!stepper.enabled)
        {
            enable_stepper(stepper, true);
        }
        stepper.offset_pending += microsteps;
    }

    void Firmware::forget_steppers()
    {
        stop_tail_ticks_ = 0;
        for (Stepper& stepper : steppers_)
        {
            stepper.configured = false;
            stepper.enabled = false;
            stepper.enable_pin = NO_PIN;
            stepper.microstep = 0;
            stepper.offset_microstep = 0;
        }
        halt_motion();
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
            stop_motion(now);
            release_active();
            last_finished_at_ = virtual_now();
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
        // A stop tail runs to its end before anything else starts.
        if (tails_running())
        {
            return false;
        }
        const BufferedCommand& front = commands_[command_head_];
        const std::uint64_t virtual_tick = virtual_now();
        if (!hold_)
        {
            // A MOVE starts the port's step lead early, so its first steps are handed over on time.
            const std::uint64_t early =
                buffer_bytes_[front.offset] == static_cast<std::uint8_t>(MessageCode::MOVE) ? step_lead() : 0;
            const bool due = front.mode == TimingMode::AT_CLOCK ? virtual_tick + early >= front.timing
                                                                 : virtual_tick + early >= last_finished_at_ + front.timing;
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
        // A scheduled command starts exactly when it was due on the virtual clock, however late the poll is, so motion
        // and the commands after it don't drift. Every scheduled duration runs on the virtual clock, so k scales them.
        std::uint64_t start = virtual_tick;
        if (!hold_)
        {
            start = front.mode == TimingMode::AT_CLOCK ? std::max(front.timing, last_finished_at_)
                                                       : last_finished_at_ + front.timing;
        }
        active_.started_at = start;
        active_.ends_at = start;
        active_.times_out_at = now;
        active_.output_high = false;
        bool invalid = false;
        bool emergency = false;

        const protocol::Message& message = active_.message;
        switch (static_cast<MessageCode>(message.definition->code))
        {
        case MessageCode::DWELL:
            active_.ends_at = start + microseconds_to_ticks(message.values[0].bits);
            break;
        case MessageCode::SET_MOTORS_ENABLED:
        {
            const std::uint64_t mask = message.values[0].bits;
            const bool enabled = message.values[1].bits != 0;
            if (!enabled)
            {
                // A disabled driver can't follow a babystep.
                halt_motion();
            }
            for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
            {
                if ((mask & (std::uint64_t{1} << index)) != 0 && steppers_[index].configured)
                {
                    enable_stepper(steppers_[index], enabled);
                }
            }
            break;
        }
        case MessageCode::QUEUED_SET_PIN_OUTPUT:
            // Digital outputs only for now, like SET_PIN_OUTPUT: a duty cycle of half or more drives the pin high.
            release_pin(static_cast<std::uint8_t>(message.values[0].bits));
            hal::write_digital(static_cast<std::uint8_t>(message.values[0].bits),
                std::bit_cast<float>(static_cast<std::uint32_t>(message.values[1].bits)) >= 0.5f);
            break;
        case MessageCode::QUEUED_EMERGENCY_STOP:
            emergency = true;
            break;
        case MessageCode::MARKER:
            break;
        case MessageCode::BLINK_PIN:
            release_pin(static_cast<std::uint8_t>(message.values[0].bits));
            active_.ends_at = start + message.values[1].bits *
                (microseconds_to_ticks(message.values[2].bits) + microseconds_to_ticks(message.values[3].bits));
            break;
        case MessageCode::WAIT_FOR_TEMP:
            active_.times_out_at = now + milliseconds_to_ticks(message.values[3].bits);
            invalid = find_thermometer(static_cast<std::uint8_t>(message.values[0].bits)) == nullptr;
            break;
        case MessageCode::MOVE_INTO_ENDSTOPS:
            active_.times_out_at = now + milliseconds_to_ticks(message.values[0].bits);
            active_.endstops_triggered = 0;
            active_.endstops_reading = 0;
            if (!homing_is_valid(message))
            {
                invalid = true;
                break;
            }
            start_homing(message, start);
            break;
        case MessageCode::PROBE:
            active_.times_out_at = now + milliseconds_to_ticks(message.values[PROBE_TIMEOUT].bits);
            active_.probe_triggered = false;
            active_.probe_reading = false;
            active_.probe_trigger = {};
            if (!probe_is_valid(message))
            {
                invalid = true;
                break;
            }
            start_probe(message, start);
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
        case MessageCode::CONFIG_STOP_TAIL:
            stop_tail_ticks_ = microseconds_to_ticks(message.values[0].bits);
            break;
        case MessageCode::CONFIG_TMC_UART:
            invalid = !configure_tmc_uart(message);
            break;
        case MessageCode::TMC_WRITE:
        {
            const std::size_t index = static_cast<std::size_t>(message.values[0].bits);
            if (index >= MAX_STEPPERS || !steppers_[index].has_uart || message.values[1].bits > 0x7F)
            {
                invalid = true;
                break;
            }
            const Stepper& stepper = steppers_[index];
            tmc_write_.start(stepper.uart_tx_pin, stepper.uart_address, static_cast<std::uint8_t>(message.values[1].bits),
                static_cast<std::uint32_t>(message.values[2].bits), stepper.uart_baud_rate, now);
            break;
        }
        case MessageCode::SET_TIME_SCALE:
            time_scale_target_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[0].bits));
            time_scale_ramp_ = std::bit_cast<float>(static_cast<std::uint32_t>(message.values[1].bits));
            break;
        case MessageCode::CONFIG_THERMISTOR:
            invalid = !configure_thermistor(message);
            break;
        case MessageCode::CONFIG_HEATER:
            invalid = !configure_heater(message);
            break;
        case MessageCode::CONFIG_TEMPERATURE_FAN:
            invalid = !configure_temperature_fan(message);
            break;
        case MessageCode::SET_TARGET_TEMP:
        case MessageCode::TURN_HEATER_OFF:
        {
            Heater* heater = find_heater(message.values[0].bits);
            if (heater == nullptr)
            {
                invalid = true;
                break;
            }
            heater->requested = static_cast<MessageCode>(message.definition->code) == MessageCode::SET_TARGET_TEMP
                ? static_cast<double>(message.values[1].bits) / 1000.0
                : 0.0;
            apply_target(*heater);
            break;
        }
        default:
            break;
        }

        // The buffer space is freed (and reported) when the command finishes.
        command_head_ = (command_head_ + 1) % MAX_BUFFERED_COMMANDS;
        --command_count_;
        has_active_ = true;
        if (emergency)
        {
            // Discards this command with the rest of the buffer, as EMERGENCY_STOP does.
            emergency_stop(nullptr);
            return false;
        }
        if (invalid)
        {
            // A MOVE or MOVE_INTO_ENDSTOPS that doesn't match the board's steppers would lose track of their
            // positions, and a heater or thermistor that can't be set up can't be trusted: stop.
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
        const bool conditional =
            code == MessageCode::MOVE_INTO_ENDSTOPS || code == MessageCode::PROBE || code == MessageCode::WAIT_FOR_TEMP;
        const std::uint64_t virtual_tick = virtual_now();
        if (code == MessageCode::TMC_WRITE)
        {
            const tmc::Write::State state = tmc_write_.poll(now);
            if (state == tmc::Write::State::FAILED)
            {
                // The driver may be running on its power-up microstepping and current: stop rather than move wrongly.
                report_fault(protocol::FAULT::DRIVER_UNREACHABLE, static_cast<std::uint32_t>(active_.message.values[0].bits),
                    static_cast<std::int64_t>(tmc_write_.failure_detail()));
                return false;
            }
            if (state == tmc::Write::State::BUSY)
            {
                return false;
            }
            // It took as long as the UART did; the commands after it are timed from when it finished.
            return finish_active(virtual_tick, status, std::span<const std::uint8_t>(data.data(), 0), false);
        }
        if (!conditional)
        {
            // A MOVE finishes the port's step lead early (its steps are all handed over by then), so the next one can
            // start early too; it still ends at ends_at.
            const std::uint64_t early = code == MessageCode::MOVE ? step_lead() : 0;
            done = virtual_tick + early >= active_.ends_at && (code != MessageCode::MOVE || motion_done());
        }
        if (code == MessageCode::BLINK_PIN && !done)
        {
            drive_blink(virtual_tick);
        }
        if (!done)
        {
            return false;
        }
        // A scheduled command ends exactly when planned, so the next AFTER_PREVIOUS command doesn't drift.
        const std::uint64_t finished_at = conditional ? virtual_tick : active_.ends_at;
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
            // A thermistor without a reading yet reads 0, so the wait goes on.
            const Thermometer* thermometer = find_thermometer(static_cast<std::uint8_t>(message.values[0].bits));
            const std::uint64_t temperature = thermometer != nullptr && thermometer->read
                ? static_cast<std::uint64_t>(std::llround(thermometer->kelvin * 1000.0))
                : 0;
            // The offset of a heater on this thermistor shifts the range while the heater is on.
            std::int64_t offset = 0;
            for (const Heater& heater : heaters_)
            {
                if (heater.configured && heater.thermometer_pin == message.values[0].bits && heater.requested > 0)
                {
                    offset = std::llround(heater.offset * 1000.0);
                    break;
                }
            }
            const auto low = static_cast<std::int64_t>(message.values[1].bits) + offset;
            const auto high = static_cast<std::int64_t>(message.values[2].bits) + offset;
            const auto reading = static_cast<std::int64_t>(temperature);
            done = temperature > 0 && reading >= low && reading <= high;
            values[count++] = value(temperature);
            break;
        }
        case MessageCode::MOVE_INTO_ENDSTOPS:
        {
            // An endstop triggers once it has read triggered for its debounce time without a break; that stops its
            // stepper at once, and it stays triggered for the rest of the command.
            const std::uint64_t endstops = message.values[1].bits;
            bool all_triggered = true;
            for (std::size_t i = 0; i < endstops; ++i)
            {
                const std::size_t first = FIRST_ENDSTOP + i * ENDSTOP_FIELDS;
                const auto bit = static_cast<std::uint8_t>(1u << i);
                if ((active_.endstops_triggered & bit) != 0)
                {
                    continue;
                }
                if (!endstop_reads_triggered(message, i))
                {
                    active_.endstops_reading = static_cast<std::uint8_t>(active_.endstops_reading & ~bit);
                    all_triggered = false;
                    continue;
                }
                if ((active_.endstops_reading & bit) == 0)
                {
                    active_.endstops_reading |= bit;
                    active_.endstops_since[i] = now;
                }
                if (now - active_.endstops_since[i] >= microseconds_to_ticks(message.values[first + ENDSTOP_DEBOUNCE].bits))
                {
                    active_.endstops_triggered |= bit;
                    const std::uint64_t index = message.values[first + ENDSTOP_STEPPER].bits;
                    if (index < MAX_STEPPERS)
                    {
                        stop_homing(steppers_[index]);
                    }
                }
                all_triggered = all_triggered && (active_.endstops_triggered & bit) != 0;
            }
            done = all_triggered;
            if (!done && now >= active_.times_out_at)
            {
                stop_all_homing();
            }

            values[count++] = value(endstops);
            for (std::size_t i = 0; i < endstops; ++i)
            {
                const std::size_t first = FIRST_ENDSTOP + i * ENDSTOP_FIELDS;
                const std::uint64_t index = message.values[first + ENDSTOP_STEPPER].bits;
                const std::int64_t moved =
                    index < MAX_STEPPERS ? steppers_[index].microstep - steppers_[index].homing_start : 0;
                values[count++] = value(message.values[first + ENDSTOP_PIN].bits);
                values[count++] = value((active_.endstops_triggered & (1u << i)) != 0 ? 1 : 0);
                values[count++] = value(index);
                values[count++] = value(static_cast<std::uint64_t>(moved));
            }
            break;
        }
        case MessageCode::PROBE:
        {
            // Where each stepper is is recorded when the probe starts reading triggered (a break in the reading
            // records it again next time); once it has read triggered for its debounce time every stepper stops.
            const std::uint64_t entries = message.values[PROBE_STEPPER_COUNT].bits;
            if (!active_.probe_triggered)
            {
                const bool reads = hal::read_digital(static_cast<std::uint8_t>(message.values[PROBE_PIN].bits)) !=
                    (message.values[PROBE_INVERTED].bits != 0);
                if (!reads)
                {
                    active_.probe_reading = false;
                }
                else
                {
                    if (!active_.probe_reading)
                    {
                        active_.probe_reading = true;
                        active_.probe_since = now;
                        const std::uint64_t tick = virtual_now();
                        for (std::size_t i = 0; i < entries; ++i)
                        {
                            const Stepper& stepper =
                                steppers_[message.values[FIRST_PROBE_STEPPER + i * PROBE_FIELDS + PROBE_STEPPER].bits];
                            active_.probe_trigger[i] = std::llround(stepper.generator.position_at(tick)) -
                                stepper.homing_start * motion::SUBSTEPS_PER_MICROSTEP;
                        }
                    }
                    if (now - active_.probe_since >= microseconds_to_ticks(message.values[PROBE_DEBOUNCE].bits))
                    {
                        active_.probe_triggered = true;
                        stop_all_homing();
                    }
                }
            }
            done = active_.probe_triggered;
            if (!done && now >= active_.times_out_at)
            {
                stop_all_homing();
            }

            values[count++] = value(active_.probe_triggered ? 1 : 0);
            values[count++] = value(entries);
            for (std::size_t i = 0; i < entries; ++i)
            {
                const std::uint64_t index = message.values[FIRST_PROBE_STEPPER + i * PROBE_FIELDS + PROBE_STEPPER].bits;
                const Stepper& stepper = steppers_[index];
                values[count++] = value(index);
                values[count++] = value(static_cast<std::uint64_t>(active_.probe_triggered ? active_.probe_trigger[i] : 0));
                values[count++] = value(static_cast<std::uint64_t>(stepper.microstep - stepper.homing_start));
            }
            break;
        }
        default:
            return 0;
        }

        if (!done && now >= active_.times_out_at)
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
        // A MOVE that ends moving needs a MOVE after it to carry on, with only commands that finish at once between.
        const bool ran_dry = active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::MOVE) &&
            ends_moving() && !move_follows();
        any_finished_ = true;
        last_finished_ = command.number;
        last_finished_tick_ = real_tick(now, hal::ticks());
        last_finished_at_ = now;
        if (active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::MOVE_INTO_ENDSTOPS) ||
            active_.message.definition->code == static_cast<std::uint8_t>(MessageCode::PROBE))
        {
            // Normally every stepper has stopped by now; complete_next() finishes the command early, and nothing keeps
            // moving after it.
            stop_all_homing();
        }
        release_active();
        if (ran_dry)
        {
            run_dry();
        }
        move_steppers_ = 0;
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
        // The positions go first, so the host has them when it reads a status that says the steppers are at rest.
        const bool moving = tails_running();
        send_positions();
        const bool sent = send(MessageCode::STATUS_REPORT, {value(static_cast<std::uint8_t>(run_state_)),
            value(any_finished_ ? 1 : 0), value(last_finished_), value(moving ? 1 : 0)});
        if (moving)
        {
            rest_report_pending_ = true;
        }
        else if (sent)
        {
            rest_report_pending_ = false;
        }
        return sent;
    }

    bool Firmware::send_positions()
    {
        std::array<RawValue, 1 + 2 * MAX_STEPPERS> values{};
        std::size_t count = 0;
        for (std::size_t index = 0; index < MAX_STEPPERS; ++index)
        {
            if (steppers_[index].configured)
            {
                values[1 + 2 * count] = value(index);
                values[2 + 2 * count] = value(static_cast<std::uint64_t>(steppers_[index].microstep));
                ++count;
            }
        }
        if (count == 0)
        {
            return true;
        }
        values[0] = value(count);
        return send(MessageCode::STEPPER_POSITIONS, std::span<const RawValue>(values.data(), 1 + 2 * count));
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
        return send(code, std::span<const RawValue>(values.begin(), values.size()));
    }

    bool Firmware::send(MessageCode code, std::span<const RawValue> values)
    {
        std::array<std::uint8_t, packing::MAX_MESSAGE_LENGTH> message{};
        const protocol::CodecResult encoded = protocol::encode(code, values, message);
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

    std::uint64_t Firmware::virtual_now() const
    {
        return static_cast<std::uint64_t>(virtual_ticks_);
    }

    std::uint64_t Firmware::real_tick(std::uint64_t virtual_tick, std::uint64_t now) const
    {
        // Where a virtual tick falls on the real clock at today's k (exact while k is 1).
        const double ahead = (static_cast<double>(virtual_tick) - virtual_ticks_) / static_cast<double>(time_scale_);
        return ahead >= 0 ? now + static_cast<std::uint64_t>(ahead) : now - static_cast<std::uint64_t>(-ahead);
    }

    std::uint64_t Firmware::step_lead() const
    {
        // The port's lead is real time; on the virtual clock it covers k times as many ticks.
        return static_cast<std::uint64_t>(static_cast<double>(microseconds_to_ticks(hal::step_lead_us())) * time_scale_);
    }

    std::uint64_t Firmware::microseconds_to_ticks(std::uint64_t microseconds) const
    {
        return microseconds * hal::ticks_per_second() / 1'000'000;
    }
}
