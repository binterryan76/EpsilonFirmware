/// @file
/// Entry point of the RP2040 port. Core 0 runs the core's poll loop; core 1 will run motion_service() (stage 5).

#include "epsilon/firmware.hpp"
#include "epsilon/hal.hpp"

/// Starts the board and runs the core forever.
/// @return Never returns.
int main()
{
    epsilon::hal::init();
    epsilon::setup();
    while (true)
    {
        epsilon::poll();
    }
}
