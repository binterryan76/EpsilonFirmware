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
#include "epsilon/motion.hpp"
#include "epsilon/packing.hpp"
#include "epsilon/schema.hpp"
#include "epsilon/settings.hpp"
#include "epsilon/thermal.hpp"
#include "epsilon/tmc.hpp"

namespace epsilon
{
    /// Version of the firmware core. Reported to the host once IDENTIFY exists (stage 3).
    inline constexpr std::uint32_t FIRMWARE_VERSION = 12;

    /// Bytes of queued commands the board can hold. Each command takes its length (timing and message, without
    /// packing headers). The host tracks the free space from PROGRESS's bytes_freed (and
    /// ICommunicator.BoardCommandBufferSize until IDENTIFY reports the size).
    inline constexpr std::size_t COMMAND_BUFFER_BYTES = 4096;

    /// The most queued commands the board can hold, whatever their size.
    inline constexpr std::size_t MAX_BUFFERED_COMMANDS = 512;

    /// Numbered frames the board keeps until the host acks them.
    inline constexpr std::size_t BOARD_WINDOW_FRAMES = 64;

    /// The board resends unacked frames after this long without an ack, in milliseconds. A round trip includes the
    /// host's scheduling, which on a desktop OS can take over 15 ms, so it matches the host's default
    /// (ICommunicator.ResendTimeout).
    inline constexpr std::uint32_t BOARD_RESEND_TIMEOUT_MS = 50;

    /// The longest board name and unique id sent in IDENTIFY_RESPONSE, in bytes.
    inline constexpr std::size_t MAX_BOARD_NAME_LENGTH = 16;
    inline constexpr std::size_t MAX_UNIQUE_ID_LENGTH = 8;

    /// The board-side hold: after this long without a valid frame from the host, the board shuts down safely (heaters
    /// and motors off, buffer discarded) and reports the communication timeout until RESET. Matches the host's
    /// Constants.COMMUNICATION_HOLD_SECONDS.
    inline constexpr std::uint64_t HOST_SILENCE_TIMEOUT_MS = 300'000;

    /// The most digital inputs WATCH_PIN can watch at once.
    inline constexpr std::size_t MAX_WATCHED_PINS = 16;

    /// The most steppers a board drives (the steppers mask of MOVE has 8 bits).
    inline constexpr std::size_t MAX_STEPPERS = 8;

    /// How far ahead of the clock the core calculates steps, in microseconds, beyond the port's own lead
    /// (hal::step_lead_us(), how early the port wants each step handed over).
    inline constexpr std::uint64_t STEP_LEAD_US = 2000;

    /// CONFIG_STEPPER's enable pin when the driver has none.
    inline constexpr std::uint8_t NO_PIN = 255;

    /// PROGRESS is sent when it changes, but at most once per this many milliseconds (it is cumulative).
    inline constexpr std::uint32_t PROGRESS_INTERVAL_MS = 10;

    /// Thermistors are sampled this often, in microseconds; the samples are averaged over each control period.
    inline constexpr std::uint64_t THERMISTOR_SAMPLE_US = 5000;

    /// Temperatures are worked out from the samples, and heaters controlled and checked, this often, in milliseconds.
    inline constexpr std::uint32_t HEATER_CONTROL_MS = 100;

    /// TEMPERATURES is sent this often, in milliseconds, while the board has thermistors or heaters.
    inline constexpr std::uint32_t TEMPERATURE_REPORT_MS = 250;

    /// After a RESET, or a change to the board's thermistors or temperature controlled fans, the board waits until they
    /// have been left unchanged this long, in milliseconds, so the host has set the board up again, then drops the
    /// fans the host didn't set up again and saves the rest (see CONFIG_TEMPERATURE_FAN).
    inline constexpr std::uint32_t SETTINGS_SAVE_DELAY_MS = 5000;

    /// How a queued command's start is given, in its timing prefix.
    enum class TimingMode : std::uint8_t
    {
        AFTER_PREVIOUS = 0, ///< Start a VLQ number of ticks after the previous queued command finished.
        AT_CLOCK = 1,       ///< Start when the virtual clock reaches a tick, given as an SVLQ delta from the previous
                            ///< AT_CLOCK command's tick (from 0 at the start of the link session).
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

        /// @param stepper The board's stepper (0 to MAX_STEPPERS - 1).
        /// @return Where its curve has got to, in substeps (1/256 microstep) since it was set up: the end of the
        /// last segment whose steps were all calculated. 0 if it isn't set up.
        std::int64_t stepper_position(std::size_t stepper) const
        {
            return stepper < MAX_STEPPERS ? steppers_[stepper].position : 0;
        }

        /// @param stepper The board's stepper (0 to MAX_STEPPERS - 1).
        /// @return The microstep it is on: its steps made so far since it was set up. 0 if it isn't set up.
        std::int64_t stepper_microstep(std::size_t stepper) const
        {
            return stepper < MAX_STEPPERS ? steppers_[stepper].microstep : 0;
        }

        /// A test hook: the babystep microsteps a stepper has made (on top of stepper_microstep()).
        /// @param stepper The stepper (0 to MAX_STEPPERS - 1).
        /// @return The microsteps, 0 for a stepper out of range.
        std::int64_t stepper_babysteps(std::size_t stepper) const
        {
            return stepper < MAX_STEPPERS ? steppers_[stepper].offset_microstep : 0;
        }

        /// @param pin The board's pin id.
        /// @return The thermistor set up on the pin with CONFIG_THERMISTOR, or null if there is none (the desktop port
        /// simulates its readings from it).
        const thermal::Thermistor* thermistor(std::uint8_t pin) const;

        /// @param controller_id A temperature controller's id (CONFIG_HEATER).
        /// @return The power its heater is given (0 to 1), 0 if there is no such controller.
        double heater_power(std::uint32_t controller_id) const;

        /// @param pin The board's pin id.
        /// @return True if a temperature controlled fan (CONFIG_TEMPERATURE_FAN, or saved) runs on the pin, whether it
        /// is on or off.
        bool has_temperature_fan(std::uint8_t pin) const;

        /// @param stepper The board's stepper (0 to MAX_STEPPERS - 1).
        /// @return True if its driver is set up and enabled.
        bool stepper_enabled(std::size_t stepper) const
        {
            return stepper < MAX_STEPPERS && steppers_[stepper].configured && steppers_[stepper].enabled;
        }

        // Test hooks, used by the desktop port's C API.

        /// Stops (or allows) starting queued commands, so a test can keep them in the buffer.
        /// @param hold True to hold commands in the buffer.
        void hold_commands(bool hold)
        {
            hold_ = hold;
        }

        /// Buffers a queued command (timing prefix, then message) as if it had arrived over the link.
        /// @param command The command's bytes.
        /// @return False if it doesn't fit in the buffer or is too long; an invalid command is reported and dropped
        /// as usual (and true is returned).
        bool inject_queued(std::span<const std::uint8_t> command);

        /// A test hook: acts on an immediate message as if it had arrived from the host, without the link.
        /// @param message The message, starting with its code.
        void inject_immediate(std::span<const std::uint8_t> message);

        /// Finishes the oldest buffered command at once, as if it had run successfully.
        /// @return False if the buffer is empty or the board can't send the completion yet.
        bool complete_next();

        /// Stops as if something on the board had stopped it: discards the buffer and reports the state.
        /// @param state The state to report (EMERGENCY_STOPPED or FAULTED).
        void report_stop(protocol::RUN_STATE state);

        /// Faults as if the board had detected a problem: turns heaters and motors off, discards the buffer, reports
        /// the fault with FAULT_REPORT and then reports FAULTED. Heaters and motors will call this themselves.
        /// @param code Why the board faulted.
        /// @param entity What faulted (see the FAULT enum in protocol.def).
        /// @param detail A code-specific number, 0 if none.
        void report_fault(protocol::FAULT code, std::uint32_t entity, std::int64_t detail);

    private:
        /// A queued command in the buffer.
        struct BufferedCommand
        {
            std::uint64_t timing = 0;                  ///< Ticks: a delay, or the absolute start tick for AT_CLOCK.
            std::uint16_t number = 0;                  ///< The command's number (low 16 bits).
            std::uint16_t offset = 0;                  ///< Where its message starts in buffer_bytes_.
            std::uint16_t length = 0;                  ///< Its timing and message length: what it takes in the buffer.
            std::uint16_t message_length = 0;          ///< Its message's length (stored without the timing prefix).
            TimingMode mode = TimingMode::AFTER_PREVIOUS; ///< How its start is given.
        };

        /// A digital input watched with WATCH_PIN.
        struct PinWatch
        {
            std::uint8_t pin = 0;                  ///< The board's pin id.
            protocol::PIN_EDGES edges{};           ///< Which changes to report.
            std::uint64_t debounce = 0;            ///< Ticks the level must be steady before a change counts.
            bool level = false;                    ///< The level last settled.
            bool candidate = false;                ///< The level read last.
            std::uint64_t candidate_since = 0;     ///< When the pin started reading candidate.
            bool report_pending = false;           ///< A PIN_CHANGED is still to be sent.
            bool reported_level = false;           ///< The level it reports.
            std::uint64_t settled_at = 0;          ///< When that level settled.
        };

        /// A stepper driver set up with CONFIG_STEPPER.
        struct Stepper
        {
            bool configured = false;           ///< CONFIG_STEPPER set it up.
            std::uint8_t step_pin = 0;         ///< Each rising edge is one microstep.
            std::uint8_t dir_pin = 0;          ///< The direction pin.
            std::uint8_t enable_pin = NO_PIN;  ///< The enable pin, or NO_PIN.
            bool invert_dir = false;           ///< Positive moves drive dir_pin low.
            bool enable_high = false;          ///< A high enable_pin enables the driver.
            bool enabled = false;              ///< The driver is enabled.
            std::int64_t position = 0;         ///< Substeps since it was set up, at the start of its current segment.
            motion::Real velocity = 0;         ///< Substeps per tick at the start of its current segment.
            std::int64_t microstep = 0;        ///< Steps made since it was set up.
            motion::StepGenerator generator{}; ///< Turns its current segment into steps.
            motion::StepBuffer<motion::STEP_QUEUE_LENGTH> queue{}; ///< Steps calculated and not made yet.
            bool loaded = false;               ///< The generator holds a segment of the active MOVE.
            std::size_t segment = 0;           ///< The active MOVE's next segment for it (index of the entry).
            std::size_t segment_end = 0;       ///< One past its last segment in the active MOVE.
            std::uint64_t segment_tick = 0;    ///< The virtual tick its next segment starts at.
            bool tail = false;                 ///< The generator runs its stop tail (its steps may still be queued).
            motion::Real instant_stop_speed = 0; ///< Substeps per real tick: a stop at most this fast is instant.
            motion::Real babystep_speed = 0;   ///< Substeps per tick.
            motion::Real babystep_acceleration = 0; ///< Substeps per tick squared.
            std::int64_t offset_pending = 0;   ///< Babystep microsteps asked for and not started yet.
            std::int64_t offset_position = 0;  ///< Substeps where the babystep ramps started so far end.
            std::int64_t offset_microstep = 0; ///< Babystep microsteps made.
            std::array<motion::Segment, motion::MAX_RAMP_SEGMENTS> ramp{}; ///< The babystep ramp being run.
            std::size_t ramp_count = 0;        ///< Its segments.
            std::size_t ramp_next = 0;         ///< The next of them to start.
            motion::StepGenerator offset_generator{}; ///< Turns the ramp into steps.
            motion::StepBuffer<motion::BABYSTEP_QUEUE_LENGTH> offset_queue{}; ///< Babysteps not made yet.
            bool homing = false;               ///< MOVE_INTO_ENDSTOPS or PROBE drives it until it is stopped.
            bool homing_cruising = false;      ///< Its homing speed-up segment has been started.
            motion::Real homing_speed = 0;     ///< Substeps per tick; the sign is the direction.
            motion::Real homing_acceleration = 0; ///< Substeps per tick squared.
            std::uint64_t homing_tick = 0;     ///< The virtual tick its next homing segment starts at.
            std::int64_t homing_start = 0;     ///< Its microstep when the active MOVE_INTO_ENDSTOPS or PROBE started.
            bool has_uart = false;             ///< CONFIG_TMC_UART tied it to a TMC driver (CONFIG_STEPPER keeps it).
            std::uint8_t uart_tx_pin = 0;      ///< The driver UART's send pin, which names the UART.
            std::uint8_t uart_address = 0;     ///< The driver's UART address.
            std::uint32_t uart_baud_rate = 0;  ///< The UART's bits per second.
        };

        /// A thermistor set up with CONFIG_THERMISTOR.
        struct Thermometer
        {
            bool configured = false;         ///< CONFIG_THERMISTOR set it up.
            std::uint8_t pin = 0;            ///< Its analog input.
            thermal::Thermistor model{};     ///< How its readings become temperatures.
            std::uint32_t sum = 0;           ///< Readings added up since the last control period.
            std::uint32_t samples = 0;       ///< How many.
            bool read = false;               ///< kelvin holds a reading.
            double kelvin = 0;               ///< The last control period's average temperature; 0 if it was invalid.
            bool confirmed = false;          ///< The host set it up since the last RESET; false for one kept from
                                             ///< before (saved, or read by a temperature controlled fan RESET kept).
        };

        /// A temperature controlled fan, set up with CONFIG_TEMPERATURE_FAN or from the saved settings.
        struct TemperatureFan
        {
            bool configured = false;          ///< The slot holds a fan.
            bool confirmed = false;           ///< The host set it up since the last RESET; false for one kept from
                                              ///< before, which is dropped once the settings settle (settle_settings()).
            std::uint8_t pin = 0;             ///< Its digital output.
            std::uint8_t thermometer_pin = 0; ///< The pin of the thermistor it follows.
            bool inverted = false;            ///< It is on when its pin is low.
            std::uint32_t on_millikelvin = 0; ///< It switches on at this temperature or above.
            std::uint32_t hysteresis_millikelvin = 0; ///< And off below on_millikelvin minus this.
            bool on = false;                  ///< It runs.
            bool driven = false;              ///< Its pin has been driven to match on.
        };

        /// A temperature controller set up with CONFIG_HEATER.
        struct Heater
        {
            bool configured = false;         ///< CONFIG_HEATER set it up.
            std::uint32_t id = 0;            ///< The host's id for it.
            std::uint8_t pin = 0;            ///< The heater's digital output.
            std::uint8_t thermometer_pin = 0; ///< Its thermistor's pin.
            thermal::Controller controller{}; ///< Its PID loop and check.
            double requested = 0;            ///< The target from SET_TARGET_TEMP in kelvin, 0 while off.
            double offset = 0;               ///< SET_TEMPERATURE_OFFSET's offset, in kelvin.
            double max_target = 0;           ///< Targets with the offset are clamped to this, in kelvin.
            double power = 0;                ///< The power it is given, 0 to 1.
            std::uint64_t pwm_period = 0;    ///< Ticks per PWM cycle.
            bool output_high = false;        ///< The level its pin is driven to.
        };

        /// A fault waiting to be sent in FAULT_REPORT.
        struct PendingFault
        {
            protocol::FAULT code{};  ///< Why the board faulted.
            std::uint32_t entity = 0; ///< What faulted.
            std::uint64_t tick = 0;   ///< When it was detected.
            std::int64_t detail = 0;  ///< Code-specific, 0 if none.
        };

        /// The command being run.
        struct ActiveCommand
        {
            BufferedCommand command{};                         ///< The command as it was buffered.
            std::array<std::uint8_t, packing::MAX_COMMAND_LENGTH> bytes{}; ///< Its message (decoded values point here).
            protocol::Message message{};                       ///< Its decoded message.
            std::uint64_t started_at = 0;                      ///< Virtual tick it started.
            std::uint64_t ends_at = 0;                         ///< Virtual tick it ends (scheduled commands).
            std::uint64_t times_out_at = 0;                    ///< Real tick a conditional command times out.
            bool output_high = false;                          ///< BLINK_PIN: the level its pin is driven to.
            std::uint8_t endstops_triggered = 0;               ///< MOVE_INTO_ENDSTOPS: bit i, entry i's endstop triggered.
            std::uint8_t endstops_reading = 0;                 ///< MOVE_INTO_ENDSTOPS: bit i, entry i's endstop reads
                                                               ///< triggered and is being debounced.
            std::array<std::uint64_t, 8> endstops_since{};     ///< MOVE_INTO_ENDSTOPS: when each entry's endstop
                                                               ///< started reading triggered.
            bool probe_triggered = false;                      ///< PROBE: the probe triggered.
            bool probe_reading = false;                        ///< PROBE: the probe reads triggered and is being
                                                               ///< debounced.
            std::uint64_t probe_since = 0;                     ///< PROBE: when it started reading triggered.
            std::array<std::int64_t, 8> probe_trigger{};       ///< PROBE: each entry's stepper's position then, in
                                                               ///< substeps from where it started.
        };

        void read_from_host(std::uint64_t now);
        void handle_frame(std::uint64_t now);
        bool handle_queued(const link::Delivery& delivery);
        void handle_command(bool drop);
        void handle_immediate(std::span<const std::uint8_t> bytes, const link::Delivery& delivery, std::uint64_t now);
        // Discards the buffer (clear_queue), turns heaters and motors off, reports EMERGENCY_STOPPED.
        void emergency_stop(const link::Delivery* clearing);
        void clear_queue(const link::Delivery* clearing);
        void watch_pin(std::uint8_t pin, std::uint64_t debounce, protocol::PIN_EDGES edges, std::uint64_t now);
        void poll_watches(std::uint64_t now);
        void check_host_silence(std::uint64_t now);
        void turn_heaters_off();
        void forget_thermal();
        bool configure_thermistor(const protocol::Message& message);
        bool configure_heater(const protocol::Message& message);
        Thermometer* find_thermometer(std::uint8_t pin);
        Heater* find_heater(std::uint64_t id);
        void apply_target(Heater& heater);
        /// Sets up a temperature controlled fan (CONFIG_TEMPERATURE_FAN), replacing the one on its pin.
        /// @param message The decoded CONFIG_TEMPERATURE_FAN.
        /// @return False if the message is invalid.
        bool configure_temperature_fan(const protocol::Message& message);
        TemperatureFan* find_fan(std::uint8_t pin);
        /// Takes a free thermometer slot, freeing one kept from before RESET (and the fans reading it) if none is free.
        /// @return The slot, or null if every slot holds a thermistor the host set up.
        Thermometer* free_thermometer();
        /// Stops a temperature controlled fan: drives it off and frees its slot.
        void drop_fan(TemperatureFan& fan);
        /// Drops a temperature controlled fan kept from before RESET on a pin the host now uses for something else.
        void release_pin(std::uint8_t pin);
        /// Keeps the temperature controlled fans and the thermistors they read over RESET, unconfirmed, and forgets the
        /// rest of the thermal setup.
        void keep_fans();
        /// Sets the saved temperature controlled fans and their thermistors up, unconfirmed (at setup()).
        void load_settings();
        /// Notes that the thermal setup changed, so the settings settle SETTINGS_SAVE_DELAY_MS later.
        void settings_changed();
        /// Once the settings have settled: drops what the host didn't set up again and saves the rest if it changed.
        void settle_settings(std::uint64_t now);
        void control_fans();
        /// @return True if no stepper moves (no MOVE, stop tail, homing or babystep), so flash can be written.
        bool at_rest() const;
        void service_thermal(std::uint64_t now);
        void control_heaters(std::uint64_t now);
        void drive_heaters(std::uint64_t now);
        void send_temperatures(std::uint64_t now);
        void disable_motors();
        void configure_stepper(const protocol::Message& message);
        /// Ties a stepper to its TMC driver's UART (CONFIG_TMC_UART) and opens the UART.
        /// @param message The decoded CONFIG_TMC_UART.
        /// @return False if the message is invalid or the board can't use its pins as a UART.
        bool configure_tmc_uart(const protocol::Message& message);
        void enable_stepper(Stepper& stepper, bool enabled);
        bool move_is_valid(const protocol::Message& message) const;
        void start_move(const protocol::Message& message, std::uint64_t start);
        bool homing_is_valid(const protocol::Message& message) const;
        bool endstop_reads_triggered(const protocol::Message& message, std::size_t entry) const;
        void start_homing(const protocol::Message& message, std::uint64_t start);
        void drive_stepper(Stepper& stepper, std::uint64_t speed, std::uint64_t acceleration, std::uint64_t start);
        bool probe_is_valid(const protocol::Message& message) const;
        void start_probe(const protocol::Message& message, std::uint64_t start);
        void service_homing(Stepper& stepper, std::uint64_t until);
        void stop_homing(Stepper& stepper);
        void stop_all_homing();
        void motion_service(std::uint64_t now);
        void service_babysteps(Stepper& stepper, std::uint64_t until);
        bool motion_done() const;
        bool ends_moving() const;
        bool move_follows() const;
        void drain_steps(std::uint64_t now);
        void stop_motion(std::uint64_t now);
        void halt_motion();
        bool tails_running() const;
        void run_dry();
        void babystep(std::uint8_t stepper, std::int64_t microsteps);
        void forget_steppers();
        void cancel_from(std::uint16_t first, std::uint16_t end);
        void run_commands(std::uint64_t now);
        bool start_front(std::uint64_t now);
        bool step_active(std::uint64_t now);
        void drive_blink(std::uint64_t now);
        void release_active();
        bool finish_active(std::uint64_t now, protocol::COMMAND_STATUS status, std::span<const std::uint8_t> data,
            bool conditional);
        std::size_t conditional_result(std::uint64_t now, bool& done, protocol::COMMAND_STATUS& status,
            std::span<std::uint8_t> data);
        void update_virtual_clock(std::uint64_t now);
        void reset_time_scale(std::uint64_t now);
        void free_bytes(std::size_t bytes);
        void send_identity();
        void send_progress(std::uint64_t now);
        bool send_status();
        bool send_positions();
        void send_faults();
        void send_error(protocol::BOARD_ERROR code, std::uint32_t line);
        bool send(protocol::MessageCode code, std::initializer_list<protocol::RawValue> values);
        bool send(protocol::MessageCode code, std::span<const protocol::RawValue> values);
        bool flush_packer();
        void transmit(std::uint64_t now);
        void flush_to_host();
        std::uint64_t milliseconds_to_ticks(std::uint64_t milliseconds) const;
        std::uint64_t microseconds_to_ticks(std::uint64_t microseconds) const;
        std::uint64_t virtual_now() const;
        std::uint64_t real_tick(std::uint64_t virtual_tick, std::uint64_t now) const;
        std::uint64_t step_lead() const;

        link::Link<BOARD_WINDOW_FRAMES> link_{};

        std::array<std::uint8_t, framing::MAX_ENCODED_LENGTH> rx_frame_{}; ///< Encoded frame being received.
        std::size_t rx_length_ = 0;
        bool rx_overflow_ = false; ///< The frame being received is too long; drop it at the next delimiter.

        packing::Packer tx_packer_{}; ///< Messages to the host, packed into the next frame.
        std::array<std::uint8_t, 1024> tx_bytes_{}; ///< Encoded frames waiting for hal::write_to_host().
        std::size_t tx_head_ = 0;
        std::size_t tx_count_ = 0;

        std::array<std::uint8_t, COMMAND_BUFFER_BYTES> buffer_bytes_{};
        std::size_t bytes_head_ = 0;
        std::size_t bytes_used_ = 0;
        std::array<BufferedCommand, MAX_BUFFERED_COMMANDS> commands_{};
        std::size_t command_head_ = 0;
        std::size_t command_count_ = 0;
        std::uint64_t queued_received_ = 0; ///< Queued commands received this session: the next command's number.
        std::uint64_t at_clock_reference_ = 0; ///< The previous AT_CLOCK command's start tick this session.

        /// The queued command being received, part by part (bytes past MAX_COMMAND_LENGTH are counted, not kept).
        std::array<std::uint8_t, packing::MAX_COMMAND_LENGTH> assembly_{};
        std::size_t assembly_length_ = 0;
        bool assembly_drop_ = false; ///< The queue was cleared while the command was arriving; drop it.

        std::uint32_t bytes_freed_ = 0;     ///< Command bytes that left the buffer this session (wrapping).
        bool progress_dirty_ = false;       ///< PROGRESS changed since it was last sent.
        std::uint64_t last_progress_at_ = 0;
        std::uint64_t last_finished_tick_ = 0;

        ActiveCommand active_{};
        bool has_active_ = false;
        tmc::Write tmc_write_{};             ///< The active TMC_WRITE's transfer.
        std::uint64_t last_finished_at_ = 0; ///< Virtual tick the previous command finished.

        protocol::RUN_STATE run_state_ = protocol::RUN_STATE::RUNNING;
        bool any_finished_ = false;
        std::uint16_t last_finished_ = 0;
        std::uint32_t restart_id_ = 0;
        bool hold_ = false;

        bool identity_pending_ = false; ///< IDENTIFY_RESPONSE is still to be sent.

        std::uint64_t last_heard_at_ = 0;      ///< When a valid frame last came from the host (or setup ran).
        bool communication_timed_out_ = false; ///< The board-side hold expired; cleared by RESET.

        std::array<Stepper, MAX_STEPPERS> steppers_{};
        std::uint64_t move_steppers_ = 0; ///< The active MOVE's steppers mask, 0 if no MOVE is active.
        std::uint64_t stop_tail_ticks_ = 0; ///< How long a stop tail takes (CONFIG_STOP_TAIL); 0 stops at once.
        bool rest_report_pending_ = false; ///< A STATUS_REPORT said moving: send another once the tails end.

        std::array<Thermometer, thermal::MAX_THERMOMETERS> thermometers_{};
        std::array<Heater, thermal::MAX_HEATERS> heaters_{};
        std::uint64_t next_sample_at_ = 0;  ///< When thermistors are next sampled.
        std::uint64_t last_control_at_ = 0; ///< When heaters were last controlled.
        std::uint64_t last_report_at_ = 0;  ///< When TEMPERATURES was last sent.

        std::array<TemperatureFan, thermal::MAX_TEMPERATURE_FANS> fans_{};
        bool settings_pending_ = false;        ///< The thermal setup changed; the settings are still to settle.
        std::uint64_t settings_changed_at_ = 0; ///< When it last changed.
        std::array<std::uint8_t, settings::MAX_BYTES> saved_settings_{}; ///< What the port holds (as last loaded or
                                                                         ///< saved), so unchanged settings aren't saved.
        std::size_t saved_settings_length_ = 0;

        std::array<PinWatch, MAX_WATCHED_PINS> watches_{};
        std::size_t watch_count_ = 0;

        /// Faults not sent yet; a fault past the last slot is applied but not reported.
        std::array<PendingFault, 4> pending_faults_{};
        std::size_t pending_fault_count_ = 0;
        bool fault_status_pending_ = false; ///< STATUS_REPORT goes out once the pending faults have.
        std::size_t next_listed_pin_ = 0; ///< The next pin to send in PIN_LIST; pins().size() when done.

        bool discarding_ = false;     ///< Queued frames sent before a clearing immediate are still arriving.
        std::uint8_t discard_until_ = 0; ///< The clearing immediate's sequence number.

        bool cancelling_ = false;      ///< Commands numbered up to cancel_end_ - 1 are dropped when they arrive.
        std::uint16_t cancel_end_ = 0; ///< The first command number CANCEL_FROM didn't cancel.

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
