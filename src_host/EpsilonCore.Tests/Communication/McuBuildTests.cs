using EpsilonCore.Engine;
using EpsilonCore.Helpers;
using EpsilonCore.Tests.Fakes;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Checks that the C# and C++ halves are wired together: the firmware core's desktop DLL is built and loadable,
/// and <c>src_mcu/protocol.def</c> is embedded in EpsilonCore.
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
    /// The simulated board starts at tick 0, its clock only moves when advanced, and the core consumes received
    /// bytes without answering (there is no link layer yet).
    /// </summary>
    [Fact]
    public void DesktopBoardRunsTheCore()
    {
        NativeBoard.Start();
        Assert.Equal(0ul, NativeBoard.Ticks());

        byte[] bytes = [1, 2, 3];
        Assert.Equal((nuint)bytes.Length, NativeBoard.SendToBoard(bytes, (nuint)bytes.Length));
        NativeBoard.Advance(1000);

        Assert.Equal(1000ul, NativeBoard.Ticks());
        byte[] received = new byte[64];
        Assert.Equal((nuint)0, NativeBoard.ReceiveFromBoard(received, (nuint)received.Length));
    }

    /// <summary>
    /// <c>src_mcu/protocol.def</c> is embedded in EpsilonCore under <see cref="Constants.PROTOCOL_DEFINITION_RESOURCE"/>.
    /// </summary>
    [Fact]
    public void ProtocolDefinitionIsEmbedded()
    {
        using Stream? stream = typeof(EpsilonEngine).Assembly.GetManifestResourceStream(Constants.PROTOCOL_DEFINITION_RESOURCE);

        Assert.NotNull(stream);
        using StreamReader reader = new(stream);
        Assert.Contains("CommunicationSchema", reader.ReadToEnd());
    }
}
