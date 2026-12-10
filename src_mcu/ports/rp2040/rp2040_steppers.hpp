/// @file
/// Step output on the RP2040: each step/direction driver gets a PIO state machine that makes its steps at exact times,
/// fed from core 1. Core 0 (the firmware core's poll) hands steps over up to STEP_LEAD_US ahead of their ticks with
/// queue_step(); core 1 turns them into delays for the state machine as its FIFO has room.

#pragma once

#include <cstdint>

namespace epsilon::rp2040
{
    /// How far ahead of its tick, in microseconds, the port wants each step (hal::step_lead_us()): long enough to cover
    /// a slow poll on core 0 (USB, a long curve to sample), short enough that a stop or babystep starts soon after it
    /// is asked for.
    inline constexpr std::uint32_t STEP_LEAD_US = 3000;

    /// Starts core 1, which feeds the steppers' state machines. Called once from hal::init().
    void start_steppers();

    /// Hands one step over to its driver's state machine; the step is made at its tick, or at once if that has passed.
    /// The first step for a pin pair claims a state machine for it (8 in all) and gives the pins to PIO; with none left
    /// the step is made at once from core 0. Steps for one driver must come in tick order. Waits if the driver's queue
    /// is full, which only happens if core 1 has stopped.
    /// @param step_pin The driver's step pin (GPIO number).
    /// @param dir_pin The driver's direction pin.
    /// @param dir_high The level the direction pin needs for this step.
    /// @param tick The tick (microsecond of the RP2040's timer) the step is due.
    void queue_step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick);

    /// @param pin A GPIO number.
    /// @return True if the pin is a step or direction pin owned by a state machine, which writes it; the port then
    /// leaves it alone.
    bool owned_by_steppers(std::uint8_t pin);
}
