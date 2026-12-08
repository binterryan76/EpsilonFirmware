#include "epsilon/schema.hpp"

#include "epsilon/vlq.hpp"

#ifndef EPSILON_SCHEMA_HASH
#error "EPSILON_SCHEMA_HASH must be defined by CMake (see core/CMakeLists.txt)."
#endif

namespace epsilon::protocol
{
    namespace
    {
        /// Finds the entry that starts a message or result.
        /// @param kind EntryKind::Message or EntryKind::Result.
        /// @param code The message code (for a result, the command's code).
        /// @return Its index in SCHEMA, or SCHEMA_SIZE if there is none.
        constexpr std::size_t find_entry(EntryKind kind, std::uint8_t code)
        {
            for (std::size_t i = 0; i < SCHEMA_SIZE; ++i)
            {
                if (SCHEMA[i].kind == kind && SCHEMA[i].code == code)
                {
                    return i;
                }
            }
            return SCHEMA_SIZE;
        }

        /// Builds a table from code to SCHEMA index, so lookups don't search.
        /// @param kind EntryKind::Message or EntryKind::Result.
        /// @return For each code, its SCHEMA index, or SCHEMA_SIZE.
        consteval std::array<std::uint16_t, 256> build_index(EntryKind kind)
        {
            std::array<std::uint16_t, 256> index{};
            for (std::size_t code = 0; code < 256; ++code)
            {
                index[code] = static_cast<std::uint16_t>(find_entry(kind, static_cast<std::uint8_t>(code)));
            }
            return index;
        }

        /// SCHEMA index of each message code.
        constexpr std::array<std::uint16_t, 256> MESSAGE_INDEX = build_index(EntryKind::Message);

        /// SCHEMA index of each command's result data.
        constexpr std::array<std::uint16_t, 256> RESULT_INDEX = build_index(EntryKind::Result);

        /// The number of bytes of a fixed-width type.
        /// @param type The field type.
        /// @return 1, 2, 4 or 8, or 0 if the type isn't fixed width.
        constexpr std::size_t fixed_width(FieldType type)
        {
            switch (type)
            {
            case FieldType::U8:
            case FieldType::BOOL:
                return 1;
            case FieldType::U16:
                return 2;
            case FieldType::U32:
            case FieldType::F32:
                return 4;
            case FieldType::U64:
                return 8;
            default:
                return 0;
            }
        }

        /// Writes one field.
        /// @param type The field type.
        /// @param value The value.
        /// @param out The buffer.
        /// @param position Where to write; advanced past the field.
        /// @return Error::None or the reason it couldn't be written.
        Error write_field(FieldType type, const RawValue& value, std::span<std::uint8_t> out, std::size_t& position)
        {
            std::size_t width = fixed_width(type);
            if (width != 0)
            {
                if (width < 8 && value.bits >> (8 * width) != 0)
                {
                    return Error::OutOfRange;
                }
                if (type == FieldType::BOOL && value.bits > 1)
                {
                    return Error::BadBool;
                }
                if (out.size() - position < width)
                {
                    return Error::BufferTooSmall;
                }
                for (std::size_t i = 0; i < width; ++i)
                {
                    out[position++] = static_cast<std::uint8_t>(value.bits >> (8 * i));
                }
                return Error::None;
            }

            switch (type)
            {
            case FieldType::VLQ:
            case FieldType::SVLQ:
            {
                std::uint64_t bits = type == FieldType::SVLQ
                    ? vlq::zigzag_encode(static_cast<std::int64_t>(value.bits))
                    : value.bits;
                return vlq::write(bits, out, position) ? Error::None : Error::BufferTooSmall;
            }
            case FieldType::TEXT:
            case FieldType::BYTES:
                if (!vlq::write(value.length, out, position))
                {
                    return Error::BufferTooSmall;
                }
                if (out.size() - position < value.length)
                {
                    return Error::BufferTooSmall;
                }
                for (std::size_t i = 0; i < value.length; ++i)
                {
                    out[position++] = value.data[i];
                }
                return Error::None;
            default:
                return Error::OutOfRange;
            }
        }

        /// Reads one field.
        /// @param type The field type.
        /// @param in The bytes.
        /// @param position Where to read; advanced past the field.
        /// @param value Receives the value.
        /// @return Error::None or the reason it couldn't be read.
        Error read_field(FieldType type, std::span<const std::uint8_t> in, std::size_t& position, RawValue& value)
        {
            value = RawValue{};
            std::size_t width = fixed_width(type);
            if (width != 0)
            {
                if (in.size() - position < width)
                {
                    return Error::Truncated;
                }
                for (std::size_t i = 0; i < width; ++i)
                {
                    value.bits |= static_cast<std::uint64_t>(in[position++]) << (8 * i);
                }
                return type == FieldType::BOOL && value.bits > 1 ? Error::BadBool : Error::None;
            }

            switch (type)
            {
            case FieldType::VLQ:
            case FieldType::SVLQ:
            {
                std::uint64_t bits = 0;
                if (!vlq::read(in, position, bits))
                {
                    // Truncated if the input ends while every byte so far says "more follows".
                    for (std::size_t at = position; at < in.size() && at - position < vlq::MAX_LENGTH; ++at)
                    {
                        if ((in[at] & 0x80) == 0)
                        {
                            return Error::BadVlq;
                        }
                    }
                    return in.size() - position < vlq::MAX_LENGTH ? Error::Truncated : Error::BadVlq;
                }
                value.bits = type == FieldType::SVLQ ? static_cast<std::uint64_t>(vlq::zigzag_decode(bits)) : bits;
                return Error::None;
            }
            case FieldType::TEXT:
            case FieldType::BYTES:
            {
                std::uint64_t length = 0;
                if (!vlq::read(in, position, length))
                {
                    return Error::Truncated;
                }
                if (in.size() - position < length)
                {
                    return Error::Truncated;
                }
                value.data = in.data() + position;
                value.length = static_cast<std::size_t>(length);
                position += value.length;
                return Error::None;
            }
            default:
                return Error::OutOfRange;
            }
        }

        /// Writes the fields of the message or result starting at SCHEMA[start].
        /// @param start Index of the Message or Result entry.
        /// @param values The values in schema order.
        /// @param out The buffer.
        /// @param position Where to write; advanced past the fields.
        /// @return Error::None or the reason they couldn't be written.
        Error write_fields(std::size_t start, std::span<const RawValue> values, std::span<std::uint8_t> out,
            std::size_t& position)
        {
            std::size_t next = 0;
            for (std::size_t i = start + 1; SCHEMA[i].kind != EntryKind::End; ++i)
            {
                const SchemaEntry& entry = SCHEMA[i];
                if (entry.kind == EntryKind::Field)
                {
                    if (next >= values.size())
                    {
                        return Error::WrongValueCount;
                    }
                    Error error = write_field(entry.type, values[next++], out, position);
                    if (error != Error::None)
                    {
                        return error;
                    }
                    continue;
                }

                // A REPEAT: its count, then the fields up to END_REPEAT for each entry.
                if (next >= values.size())
                {
                    return Error::WrongValueCount;
                }
                std::uint64_t count = values[next++].bits;
                if (count > entry.max)
                {
                    return Error::TooManyEntries;
                }
                if (!vlq::write(count, out, position))
                {
                    return Error::BufferTooSmall;
                }
                std::size_t end_repeat = i + 1;
                while (SCHEMA[end_repeat].kind != EntryKind::EndRepeat)
                {
                    ++end_repeat;
                }
                for (std::uint64_t n = 0; n < count; ++n)
                {
                    for (std::size_t f = i + 1; f < end_repeat; ++f)
                    {
                        if (next >= values.size())
                        {
                            return Error::WrongValueCount;
                        }
                        Error error = write_field(SCHEMA[f].type, values[next++], out, position);
                        if (error != Error::None)
                        {
                            return error;
                        }
                    }
                }
                i = end_repeat;
            }
            return next == values.size() ? Error::None : Error::WrongValueCount;
        }

        /// Reads the fields of the message or result starting at SCHEMA[start].
        /// @param start Index of the Message or Result entry.
        /// @param in The bytes.
        /// @param position Where to read; advanced past the fields.
        /// @param out Receives the values.
        /// @return Error::None or the reason they couldn't be read.
        Error read_fields(std::size_t start, std::span<const std::uint8_t> in, std::size_t& position, Message& out)
        {
            out.definition = &SCHEMA[start];
            out.value_count = 0;
            for (std::size_t i = start + 1; SCHEMA[i].kind != EntryKind::End; ++i)
            {
                const SchemaEntry& entry = SCHEMA[i];
                if (entry.kind == EntryKind::Field)
                {
                    if (out.value_count >= MAX_VALUES)
                    {
                        return Error::TooManyValues;
                    }
                    Error error = read_field(entry.type, in, position, out.values[out.value_count++]);
                    if (error != Error::None)
                    {
                        return error;
                    }
                    continue;
                }

                // A REPEAT: its count, then the fields up to END_REPEAT for each entry.
                if (out.value_count >= MAX_VALUES)
                {
                    return Error::TooManyValues;
                }
                RawValue& count = out.values[out.value_count++];
                Error error = read_field(FieldType::VLQ, in, position, count);
                if (error != Error::None)
                {
                    return error;
                }
                if (count.bits > entry.max)
                {
                    return Error::TooManyEntries;
                }
                std::size_t end_repeat = i + 1;
                while (SCHEMA[end_repeat].kind != EntryKind::EndRepeat)
                {
                    ++end_repeat;
                }
                for (std::uint64_t n = 0; n < count.bits; ++n)
                {
                    for (std::size_t f = i + 1; f < end_repeat; ++f)
                    {
                        if (out.value_count >= MAX_VALUES)
                        {
                            return Error::TooManyValues;
                        }
                        error = read_field(SCHEMA[f].type, in, position, out.values[out.value_count++]);
                        if (error != Error::None)
                        {
                            return error;
                        }
                    }
                }
                i = end_repeat;
            }
            return Error::None;
        }
    }

    const SchemaEntry* find_message(std::uint8_t code)
    {
        std::uint16_t index = MESSAGE_INDEX[code];
        return index < SCHEMA_SIZE ? &SCHEMA[index] : nullptr;
    }

    const SchemaEntry* find_result(std::uint8_t command)
    {
        std::uint16_t index = RESULT_INDEX[command];
        return index < SCHEMA_SIZE ? &SCHEMA[index] : nullptr;
    }

    CodecResult encode(MessageCode code, std::span<const RawValue> values, std::span<std::uint8_t> out)
    {
        std::uint16_t index = MESSAGE_INDEX[static_cast<std::uint8_t>(code)];
        if (index >= SCHEMA_SIZE)
        {
            return {Error::UnknownMessage, 0};
        }
        if (out.empty())
        {
            return {Error::BufferTooSmall, 0};
        }
        out[0] = static_cast<std::uint8_t>(code);
        std::size_t position = 1;
        Error error = write_fields(index, values, out, position);
        return error == Error::None ? CodecResult{Error::None, position} : CodecResult{error, 0};
    }

    CodecResult encode_result(MessageCode command, std::span<const RawValue> values, std::span<std::uint8_t> out)
    {
        std::uint16_t index = RESULT_INDEX[static_cast<std::uint8_t>(command)];
        if (index >= SCHEMA_SIZE)
        {
            return {Error::UnknownMessage, 0};
        }
        std::size_t position = 0;
        Error error = write_fields(index, values, out, position);
        return error == Error::None ? CodecResult{Error::None, position} : CodecResult{error, 0};
    }

    CodecResult decode(std::span<const std::uint8_t> in, Message& out)
    {
        if (in.empty())
        {
            return {Error::Truncated, 0};
        }
        std::uint16_t index = MESSAGE_INDEX[in[0]];
        if (index >= SCHEMA_SIZE)
        {
            return {Error::UnknownMessage, 0};
        }
        std::size_t position = 1;
        Error error = read_fields(index, in, position, out);
        return error == Error::None ? CodecResult{Error::None, position} : CodecResult{error, 0};
    }

    CodecResult decode_result(MessageCode command, std::span<const std::uint8_t> in, Message& out)
    {
        std::uint16_t index = RESULT_INDEX[static_cast<std::uint8_t>(command)];
        if (index >= SCHEMA_SIZE)
        {
            return {Error::UnknownMessage, 0};
        }
        std::size_t position = 0;
        Error error = read_fields(index, in, position, out);
        return error == Error::None ? CodecResult{Error::None, position} : CodecResult{error, 0};
    }

    std::uint32_t schema_hash()
    {
        return EPSILON_SCHEMA_HASH;
    }
}
