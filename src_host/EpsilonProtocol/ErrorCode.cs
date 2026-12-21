namespace EpsilonCore.Communication;

/// <summary>
/// The errors a board reports in an <c>ERROR</c> message (the <c>BOARD_ERROR</c> enum of <c>protocol.def</c>).
/// </summary>
public enum ErrorCode
{
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
    UartOverrun = 1,
    UartBaudRate,
    UartParity,
    CommandBufferFull,
    SerialFrame,
    SerialOverrun,
    SerialRXOver,
    SerialRXParity,
    SerialTXFull,
    Unknown,
    InvalidMessage,
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member
}
