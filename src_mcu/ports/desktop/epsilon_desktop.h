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
#define EPSILON_DESKTOP_ABI_VERSION 2

/// One message value in wire units, as epsilon::protocol::RawValue, but with TEXT and BYTES given as an offset
/// into a separate byte array so the struct can cross the C boundary.
typedef struct epsilon_raw_value
{
    /// Integer bits (two's complement if signed), float bits, 0/1, or a REPEAT's entry count.
    uint64_t bits;
    /// TEXT and BYTES: offset of the bytes in the accompanying byte array.
    uint32_t offset;
    /// TEXT and BYTES: number of bytes.
    uint32_t length;
} epsilon_raw_value;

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

// Test hooks: the core's schema and framing, so the C# tests can check both sides agree.

/// @return The schema hash the core was built with (epsilon::protocol::schema_hash()).
EPSILON_DESKTOP_API uint32_t epsilon_desktop_schema_hash(void);

/// Encodes a message (or, if @p is_result, a command's COMMAND_RESULT data) with the core's encoder.
/// @param code The message code, or the command's code for result data.
/// @param is_result Nonzero to encode result data.
/// @param values The values in schema order.
/// @param count The number of values.
/// @param blob The bytes that TEXT and BYTES values point into (may be null if there are none).
/// @param out Where to write the bytes.
/// @param capacity The size of @p out.
/// @return The bytes written, or minus the epsilon::protocol::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_encode_message(uint8_t code, uint8_t is_result,
    const epsilon_raw_value* values, size_t count, const uint8_t* blob, uint8_t* out, size_t capacity);

/// Decodes a message (or, if @p is_result, a command's COMMAND_RESULT data) with the core's decoder.
/// @param bytes The bytes. TEXT and BYTES values are returned as offsets into them.
/// @param length The number of bytes.
/// @param is_result Nonzero to decode result data.
/// @param result_of For result data, the command's code; otherwise ignored.
/// @param code Receives the message code (for result data, @p result_of).
/// @param values Receives the values.
/// @param capacity The size of @p values.
/// @param count Receives the number of values.
/// @return The bytes read, or minus the epsilon::protocol::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_decode_message(const uint8_t* bytes, size_t length, uint8_t is_result,
    uint8_t result_of, uint8_t* code, epsilon_raw_value* values, size_t capacity, size_t* count);

/// @return The CRC-16/CCITT-FALSE of the bytes (epsilon::framing::crc16()).
EPSILON_DESKTOP_API uint16_t epsilon_desktop_crc16(const uint8_t* bytes, size_t length);

/// Encodes a frame with the core's framing (content, CRC, COBS, delimiter).
/// @return The bytes written, or minus the epsilon::framing::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_frame_encode(const uint8_t* content, size_t length, uint8_t* out,
    size_t capacity);

/// Decodes a frame (without its delimiter) with the core's framing.
/// @return The content length, or minus the epsilon::framing::Error.
EPSILON_DESKTOP_API int32_t epsilon_desktop_frame_decode(const uint8_t* encoded, size_t length, uint8_t* out,
    size_t capacity);

#ifdef __cplusplus
}
#endif
