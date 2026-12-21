using EpsilonCore.Tests.Fakes;
using EpsilonProtocol;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Checks that the C# and C++ halves are wired together: the firmware core's desktop DLL is built and loadable,
/// and <c>src_mcu/protocol.def</c> is embedded in EpsilonProtocol.
/// </summary>
public class McuBuildTests
{
    /// <summary>
    /// The DLL next to the tests has the C API that <see cref="NativeBoard"/> declares.
    /// </summary>
    [Fact]
    public void DesktopDllHasTheExpectedAbiVersion()
    {
        Assert.Equal(NativeBoard.EXPECTED_ABI_VERSION, NativeBoard.AbiVersion());
        Assert.True(NativeBoard.FirmwareVersion() >= 1);
    }

    /// <summary>
    /// A simulated board starts at tick 0, its clock only moves when advanced, and it ignores bytes that aren't a
    /// frame.
    /// </summary>
    [Fact]
    public void DesktopBoardRunsTheCore()
    {
        lock (NativeBoard.BoardLock)
        {
            int board = NativeBoard.Create(FakeBoard.CLOCK_HZ);
            Assert.True(board >= 0);
            try
            {
                NativeBoard.Start(board, 7);
                Assert.Equal(0ul, NativeBoard.Ticks(board));
                Assert.Equal(7u, NativeBoard.RestartId(board));

                byte[] bytes = [1, 2, 3, 0];
                Assert.Equal((nuint)bytes.Length, NativeBoard.SendToBoard(board, bytes, (nuint)bytes.Length));
                NativeBoard.Advance(board, 1000);

                Assert.Equal(1000ul, NativeBoard.Ticks(board));
                byte[] received = new byte[64];
                Assert.Equal((nuint)0, NativeBoard.ReceiveFromBoard(board, received, (nuint)received.Length));
            }
            finally
            {
                NativeBoard.Destroy(board);
            }
        }
    }

    /// <summary>
    /// <c>src_mcu/protocol.def</c> is embedded in EpsilonProtocol under <see cref="CommunicationSchema.PROTOCOL_DEFINITION_RESOURCE"/>.
    /// </summary>
    [Fact]
    public void ProtocolDefinitionIsEmbedded()
    {
        using Stream? stream = typeof(CommunicationSchema).Assembly.GetManifestResourceStream(CommunicationSchema.PROTOCOL_DEFINITION_RESOURCE);

        Assert.NotNull(stream);
        using StreamReader reader = new(stream);
        Assert.Contains("CommunicationSchema", reader.ReadToEnd());
    }
}
