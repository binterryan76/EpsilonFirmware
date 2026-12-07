#pragma once

/// @file
/// C API of the desktop port: the firmware core as a shared library that the C# tests (FakeBoard) load.
///
/// The library simulates one board: its clock only moves when the host calls epsilon_desktop_advance(), so tests
/// are deterministic. Bytes are exchanged through fixed-size queues. Not thread safe: call from one thread.
/// The matching C# declarations are in src_host/EpsilonCore.Tests/Fakes/NativeBoard.cs.

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define EPSILON_DESKTOP_API __declspec(dllexport)
#else
#define EPSILON_DESKTOP_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/// Version of this C API. Changes whenever a function here changes, so the host can refuse a stale DLL.
#define EPSILON_DESKTOP_ABI_VERSION 1

/// @return EPSILON_DESKTOP_ABI_VERSION.
EPSILON_DESKTOP_API int32_t epsilon_desktop_abi_version(void);

/// @return The core's epsilon::FIRMWARE_VERSION.
EPSILON_DESKTOP_API uint32_t epsilon_desktop_firmware_version(void);

/// Simulates a board power-up: clears the clock and both byte queues, then runs hal::init() and setup().
EPSILON_DESKTOP_API void epsilon_desktop_start(void);

/// Moves the simulated clock forward, then runs one poll() of the core.
/// @param ticks How many ticks to advance the clock by.
EPSILON_DESKTOP_API void epsilon_desktop_advance(uint64_t ticks);

/// @return The simulated board clock, in ticks.
EPSILON_DESKTOP_API uint64_t epsilon_desktop_ticks(void);

/// Passes bytes from the host to the board.
/// @param data The bytes.
/// @param length The number of bytes in @p data.
/// @return The number of bytes accepted; fewer than @p length if the board's receive queue is full.
EPSILON_DESKTOP_API size_t epsilon_desktop_send_to_board(const uint8_t* data, size_t length);

/// Takes bytes the board sent to the host.
/// @param buffer Where to put the bytes.
/// @param capacity The size of @p buffer.
/// @return The number of bytes written to @p buffer.
EPSILON_DESKTOP_API size_t epsilon_desktop_receive_from_board(uint8_t* buffer, size_t capacity);

#ifdef __cplusplus
}
#endif
