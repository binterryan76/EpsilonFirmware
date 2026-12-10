/// @file
/// Entry point of the RP2040 port. Core 0 runs the core's poll loop (which calculates the steps); core 1 feeds them to
/// the PIO state machines that make them (rp2040_steppers.cpp).

#include "epsilon/firmware.hpp"
#include "epsilon/hal.hpp"

namespace
{
    /// The board's firmware core. Static, so it is not on the stack.
    epsilon::Firmware firmware;
}

/// Starts the board and runs the core forever.
/// @return Never returns.
int main()
{
    epsilon::hal::init();
    firmware.setup();
    while (true)
    {
        firmware.poll();
    }
}
