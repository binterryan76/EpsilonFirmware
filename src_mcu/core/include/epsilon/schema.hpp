#pragma once

/// @file
/// The message schema, built from protocol.def with X-macros, and the encoder and decoder that walk it.
///
/// protocol.def is included three times: for the message codes (MessageCode), for the enums, and for SCHEMA, a
/// flat table of entries (a message, its fields, REPEAT markers, END). encode() and decode() interpret the table,
/// so adding a message never needs new C++ code to read or write it.
///
/// Values are passed as RawValue, already in wire units (the host does the unit conversion): integers as their
/// bits (signed ones as two's complement), F32 as the float's bit pattern, BOOL as 0 or 1, TEXT and BYTES as a
/// pointer and length, and a REPEAT as its entry count followed by each entry's fields.

#include <array>
#include <cstddef>
#include <cstdint>
#include <span>

namespace epsilon::protocol
{
    /// Every message code in protocol.def.
    enum class MessageCode : std::uint8_t
    {
#define MESSAGE(name, code, kind) name = code,
#define RESULT(command)
#define FIELD(name, type, scale, unit)
#define REPEAT(name, max)
#define END_REPEAT
#define END
#define ENUM(name)
#define VALUE(name, number)
#define END_ENUM
#include "protocol.def"
#undef MESSAGE
#undef RESULT
#undef FIELD
#undef REPEAT
#undef END_REPEAT
#undef END
#undef ENUM
#undef VALUE
#undef END_ENUM
    };

    // The ENUMs in protocol.def, such as RUN_STATE.
#define MESSAGE(name, code, kind)
#define RESULT(command)
#define FIELD(name, type, scale, unit)
#define REPEAT(name, max)
#define END_REPEAT
#define END
#define ENUM(name) enum class name : std::uint8_t {
#define VALUE(name, number) name = number,
#define END_ENUM };
#include "protocol.def"
#undef MESSAGE
#undef RESULT
#undef FIELD
#undef REPEAT
#undef END_REPEAT
#undef END
#undef ENUM
#undef VALUE
#undef END_ENUM

    /// Who sends a message and how the board treats it.
    enum class MessageKind : std::uint8_t
    {
        QUEUED,     ///< Host to board, stored in the command buffer.
        IMMEDIATE,  ///< Host to board, acted on at once.
        FROM_BOARD, ///< Board to host.
        RESULT,     ///< The command-specific data of a COMMAND_RESULT.
    };

    /// How a field is written on the wire.
    enum class FieldType : std::uint8_t
    {
        U8,    ///< 1 byte.
        U16,   ///< 2 bytes, little endian.
        U32,   ///< 4 bytes, little endian.
        U64,   ///< 8 bytes, little endian.
        VLQ,   ///< Unsigned LEB128.
        SVLQ,  ///< Signed, zigzag then LEB128.
        F32,   ///< IEEE 754 float, little endian.
        BOOL,  ///< 1 byte, 0 or 1.
        TEXT,  ///< VLQ length, then UTF-8 bytes.
        BYTES, ///< VLQ length, then bytes.
    };

    /// What a SchemaEntry is.
    enum class EntryKind : std::uint8_t
    {
        Message,   ///< MESSAGE(name, code, kind): starts a message.
        Result,    ///< RESULT(command): starts a command's COMMAND_RESULT data.
        Field,     ///< FIELD(name, type, scale, unit).
        Repeat,    ///< REPEAT(name, max): a VLQ count, then the entries up to EndRepeat for each entry.
        EndRepeat, ///< END_REPEAT.
        End,       ///< END: ends a message or result.
    };

    /// Errors from encode() and decode(). Never 0 on failure.
    enum class Error : std::uint8_t
    {
        None = 0,          ///< Success.
        UnknownMessage,    ///< No message (or result) has this code.
        Truncated,         ///< The bytes end before the message does.
        BadVlq,            ///< A VLQ is longer than 10 bytes or doesn't fit 64 bits.
        BadBool,           ///< A BOOL is neither 0 nor 1.
        OutOfRange,        ///< A value doesn't fit its field's type.
        TooManyEntries,    ///< A REPEAT has more entries than its maximum.
        WrongValueCount,   ///< encode() was given more or fewer values than the message has.
        TooManyValues,     ///< A message has more values than Message::values holds.
        BufferTooSmall,    ///< The output buffer is too small.
    };

    /// One line of protocol.def.
    struct SchemaEntry
    {
        EntryKind kind;           ///< What this entry is.
        const char* name;         ///< Message, field or repeat name; for a Result, the command's name.
        std::uint8_t code;        ///< Message code (Message and Result).
        MessageKind message_kind; ///< Message kind (Message and Result).
        FieldType type;           ///< Field type (Field).
        std::uint32_t scale;      ///< Wire value = value in unit × scale (Field).
        const char* unit;         ///< Unit or enum name (Field).
        std::uint16_t max;        ///< Most entries (Repeat).
    };

    /// protocol.def as a flat table, in file order.
    inline constexpr SchemaEntry SCHEMA[] = {
#define MESSAGE(name, code, kind) {EntryKind::Message, #name, code, MessageKind::kind, FieldType::U8, 0, "", 0},
#define RESULT(command) {EntryKind::Result, #command, static_cast<std::uint8_t>(MessageCode::command), MessageKind::RESULT, FieldType::U8, 0, "", 0},
#define FIELD(name, type, scale, unit) {EntryKind::Field, #name, 0, MessageKind::QUEUED, FieldType::type, scale, #unit, 0},
#define REPEAT(name, max) {EntryKind::Repeat, #name, 0, MessageKind::QUEUED, FieldType::VLQ, 1, "NONE", max},
#define END_REPEAT {EntryKind::EndRepeat, "", 0, MessageKind::QUEUED, FieldType::U8, 0, "", 0},
#define END {EntryKind::End, "", 0, MessageKind::QUEUED, FieldType::U8, 0, "", 0},
#define ENUM(name)
#define VALUE(name, number)
#define END_ENUM
#include "protocol.def"
#undef MESSAGE
#undef RESULT
#undef FIELD
#undef REPEAT
#undef END_REPEAT
#undef END
#undef ENUM
#undef VALUE
#undef END_ENUM
    };

    /// The number of entries in SCHEMA.
    inline constexpr std::size_t SCHEMA_SIZE = sizeof(SCHEMA) / sizeof(SCHEMA[0]);

    /// The most values one message can hold (every REPEAT at its maximum).
    inline constexpr std::size_t MAX_VALUES = 64;

    /// One value of a message, in wire units.
    struct RawValue
    {
        std::uint64_t bits = 0;            ///< Integer bits (two's complement if signed), float bits, 0/1 or a REPEAT count.
        const std::uint8_t* data = nullptr; ///< TEXT and BYTES: the bytes.
        std::size_t length = 0;             ///< TEXT and BYTES: the number of bytes.
    };

    /// A decoded message.
    struct Message
    {
        const SchemaEntry* definition = nullptr; ///< The Message or Result entry in SCHEMA.
        std::size_t value_count = 0;             ///< The number of values used.
        std::array<RawValue, MAX_VALUES> values{}; ///< The values in schema order; REPEATs as count then entries.
    };

    /// The outcome of encode() or decode().
    struct CodecResult
    {
        Error error = Error::None; ///< Error::None on success.
        std::size_t length = 0;    ///< Bytes written (encode) or read (decode).
    };

    /// Checks the table's structure: every message ends with END, REPEATs aren't nested and end with END_REPEAT,
    /// fields only appear inside a message, and no message can have more than MAX_VALUES values.
    /// @return True if the table is well formed.
    consteval bool schema_is_valid()
    {
        bool in_message = false;
        bool in_repeat = false;
        std::size_t values = 0;
        std::size_t repeat_values = 0;
        std::uint16_t repeat_max = 0;
        for (const SchemaEntry& entry : SCHEMA)
        {
            switch (entry.kind)
            {
            case EntryKind::Message:
            case EntryKind::Result:
                if (in_message)
                {
                    return false;
                }
                in_message = true;
                values = 0;
                break;
            case EntryKind::Field:
                if (!in_message)
                {
                    return false;
                }
                if (in_repeat)
                {
                    ++repeat_values;
                }
                else
                {
                    ++values;
                }
                break;
            case EntryKind::Repeat:
                if (!in_message || in_repeat || entry.max == 0)
                {
                    return false;
                }
                in_repeat = true;
                repeat_values = 0;
                repeat_max = entry.max;
                break;
            case EntryKind::EndRepeat:
                if (!in_repeat)
                {
                    return false;
                }
                in_repeat = false;
                values += 1 + repeat_values * repeat_max;
                break;
            case EntryKind::End:
                if (!in_message || in_repeat || values > MAX_VALUES)
                {
                    return false;
                }
                in_message = false;
                break;
            }
        }
        return !in_message;
    }

    static_assert(schema_is_valid(), "protocol.def is malformed or a message has more than MAX_VALUES values");

    /// Finds a message by code.
    /// @param code The message code.
    /// @return Its Message entry, or nullptr if no message has this code.
    const SchemaEntry* find_message(std::uint8_t code);

    /// Finds the COMMAND_RESULT data definition of a queued command.
    /// @param command The command's message code.
    /// @return Its Result entry, or nullptr if the command has no result data.
    const SchemaEntry* find_result(std::uint8_t command);

    /// Encodes a message: its code, then its fields.
    /// @param code The message code.
    /// @param values The values in schema order.
    /// @param out Where to write the message.
    /// @return The bytes written, or an error.
    CodecResult encode(MessageCode code, std::span<const RawValue> values, std::span<std::uint8_t> out);

    /// Encodes a command's COMMAND_RESULT data (its fields only, no code).
    /// @param command The command's message code.
    /// @param values The values in schema order.
    /// @param out Where to write the data.
    /// @return The bytes written, or an error.
    CodecResult encode_result(MessageCode command, std::span<const RawValue> values, std::span<std::uint8_t> out);

    /// Decodes one message from the start of @p in. Messages have no length prefix: the schema says where each ends.
    /// TEXT and BYTES values point into @p in.
    /// @param in The bytes, starting with a message code.
    /// @param out Receives the message.
    /// @return The bytes read, or an error.
    CodecResult decode(std::span<const std::uint8_t> in, Message& out);

    /// Decodes a command's COMMAND_RESULT data.
    /// @param command The command's message code.
    /// @param in The data.
    /// @param out Receives the values.
    /// @return The bytes read, or an error.
    CodecResult decode_result(MessageCode command, std::span<const std::uint8_t> in, Message& out);

    /// The schema hash: the first 4 bytes of the SHA-256 of protocol.def's text with '\r' removed, read big endian.
    /// Computed by CMake when it configures the build.
    /// @return The hash.
    std::uint32_t schema_hash();
}
