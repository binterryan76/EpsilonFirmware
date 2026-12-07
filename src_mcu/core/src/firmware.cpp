#include "epsilon/firmware.hpp"

#include <array>

#include "epsilon/hal.hpp"

namespace epsilon
{
    namespace
    {
        /// Bytes read from the host in one call to poll().
        std::array<std::uint8_t, 64> receive_buffer{};
    }

    void setup()
    {
    }

    void poll()
    {
        // Until the link layer exists (stage 2 of "Communication protocol v2"), received bytes are read and dropped.
        while (hal::read_from_host(receive_buffer) > 0)
        {
        }
    }
}
