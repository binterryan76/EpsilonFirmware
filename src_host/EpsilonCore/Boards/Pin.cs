namespace EpsilonCore.Boards;

/// <summary>
/// A pin of one of the machine's boards, named by the board's own name for it (see <see cref="BoardIdentity.Pins"/>).
/// </summary>
public record Pin : IPin
{
    /// <summary>
    /// Creates a pin. Its <see cref="BoardsPinId"/> is filled in when <see cref="Commands.SetupCommands.AddPinCommand"/>
    /// is planned.
    /// </summary>
    /// <param name="boardPinName"><inheritdoc cref="BoardPinName" path="/summary"/></param>
    /// <param name="name"><inheritdoc cref="Name" path="/summary"/></param>
    /// <param name="boardId"><inheritdoc cref="BoardId" path="/summary"/></param>
    /// <param name="isOutput"><inheritdoc cref="IsOutput" path="/summary"/></param>
    /// <param name="isDigital"><inheritdoc cref="IsDigital" path="/summary"/></param>
    public Pin(
        string boardPinName,
        string name,
        uint boardId,
        bool isOutput,
        bool isDigital)
    {
        BoardPinName = boardPinName;
        Name = name;
        BoardId = boardId;
        IsOutput = isOutput;
        IsDigital = isDigital;
    }

    /// <inheritdoc/>
    public uint BoardId { get; init; }

    /// <inheritdoc/>
    public uint Id { get; init; } = 0;

    /// <summary>
    /// What the pin is for in this machine, such as "X Endstop".
    /// </summary>
    public string Name { get; init; }

    /// <inheritdoc/>
    public string BoardPinName { get; init; }

    /// <inheritdoc/>
    public byte BoardsPinId { get; init; }

    /// <inheritdoc/>
    public bool IsOutput { get; init; }

    /// <inheritdoc/>
    public bool IsDigital { get; init; }

    /// <inheritdoc/>
    public bool LiveAdjustable { get; init; }

    /// <summary>
    /// Returns the command that would add this pin again as it is configured, live adjustable or not. For exporting a machine as a
    /// setup script; its id is assigned again when the command is planned.
    /// </summary>
    /// <returns>The command.</returns>
    public Commands.SetupCommands.AddPinCommand ToSetupCommand() => new(this, LiveAdjustable: LiveAdjustable);
}
