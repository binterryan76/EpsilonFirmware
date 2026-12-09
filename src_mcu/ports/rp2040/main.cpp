/// @file
/// Entry point of the RP2040 port. Core 0 runs the core's poll loop; core 1 will run motion_service() (stage 5).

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
