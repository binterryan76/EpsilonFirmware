using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Communication;

/// <summary>
/// A protocol v2 message for one board: its bytes (code, then fields, as defined in <c>protocol.def</c>) and where to
/// send them. Commands create these alongside their v1 <see cref="DataPacket"/>s until the engine switches to v2.
/// </summary>
/// <param name="CommunicatorId">The communicator of the board to send it to.</param>
/// <param name="Definition">The message's definition.</param>
/// <param name="Bytes">The encoded message.</param>
public sealed record BoardMessage(uint CommunicatorId, MessageDefinition Definition, ImmutableArray<byte> Bytes)
{
    /// <summary>
    /// Encodes a message with <see cref="CommunicationSchema.Encode(string, SchemaValue[])"/>.
    /// </summary>
    /// <param name="communicatorId">The communicator of the board to send it to.</param>
    /// <param name="messageName">The message's name in <c>protocol.def</c>.</param>
    /// <param name="values">Its values in schema order.</param>
    /// <returns>The message, or an error if the values don't match the schema.</returns>
    public static Result<BoardMessage> Encode(uint communicatorId, string messageName, params SchemaValue[] values)
    {
        Result<MessageDefinition> definition = CommunicationSchema.FindMessage(messageName);
        if (definition.IsError)
            return definition.Exception!;

        Result<byte[]> bytes = CommunicationSchema.Encode(definition.Value!, values);
        if (bytes.IsError)
            return bytes.Exception!;

        return new BoardMessage(communicatorId, definition.Value!, [.. bytes.Value!]);
    }

    /// <summary>
    /// Encodes the same message for each communicator.
    /// </summary>
    /// <param name="communicatorIds">The communicators.</param>
    /// <param name="messageName">The message's name in <c>protocol.def</c>.</param>
    /// <param name="values">Its values in schema order.</param>
    /// <returns>One message per communicator, or an error if the values don't match the schema.</returns>
    public static Result<IImmutableList<BoardMessage>> EncodeForEach(IEnumerable<uint> communicatorIds, string messageName, params SchemaValue[] values)
    {
        List<BoardMessage> messages = [];
        foreach (uint communicatorId in communicatorIds)
        {
            Result<BoardMessage> message = Encode(communicatorId, messageName, values);
            if (message.IsError)
                return message.Exception!;
            messages.Add(message.Value!);
        }

        return ImmutableList.CreateRange(messages);
    }

    /// <summary>
    /// Describes the message for logs.
    /// </summary>
    /// <returns>The board's communicator and the decoded message.</returns>
    public override string ToString() => $"to {CommunicatorId}: {CommunicationSchema.Describe(Bytes.AsSpan())}";
}
