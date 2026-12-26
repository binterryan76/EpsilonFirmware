using EpsilonCore.Communication;
using EpsilonCore.IoDevices;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Machines;

/// <summary>
/// The latest values measured by a <see cref="Machine"/>'s boards, such as temperatures and board statuses.
/// Measured values have no history and are never reverted when commands are discarded, so they are kept here
/// instead of in the immutable <see cref="MachineStatePredicted"/>.
/// Thread safe: writers swap in a new immutable dictionary, so readers never block and always see a consistent snapshot.
/// </summary>
public class MachineStateMeasured
{
    private ImmutableDictionary<uint, Temperature> temperatures = ImmutableDictionary<uint, Temperature>.Empty;
    private ImmutableDictionary<uint, BoardStatus> boardStatuses = ImmutableDictionary<uint, BoardStatus>.Empty;
    private ImmutableDictionary<IoDeviceKey, bool> digitalInputs = ImmutableDictionary<IoDeviceKey, bool>.Empty;
    private ImmutableDictionary<uint, double> heaterPowers = ImmutableDictionary<uint, double>.Empty;

    /// <summary>
    /// Latest measured temperature of each thermometer, keyed by thermometer id.
    /// </summary>
    public IImmutableDictionary<uint, Temperature> Temperatures => Volatile.Read(ref temperatures);

    /// <summary>
    /// Latest power given to each temperature controller's heater, from 0 to 1, keyed by temperature controller id.
    /// </summary>
    public IImmutableDictionary<uint, double> HeaterPowers => Volatile.Read(ref heaterPowers);

    /// <summary>
    /// Latest <see cref="BoardStatus"/> reported by each board, keyed by communicator id.
    /// </summary>
    public IImmutableDictionary<uint, BoardStatus> BoardStatuses => Volatile.Read(ref boardStatuses);

    /// <summary>
    /// Latest state of each watched <see cref="DigitalInput"/> (true if active), keyed by its key. Only inputs watched
    /// with <see cref="Commands.ImmediateCommands.WatchPinImmediateCommand"/> are here.
    /// </summary>
    public IImmutableDictionary<IoDeviceKey, bool> DigitalInputs => Volatile.Read(ref digitalInputs);

    /// <summary>
    /// Returns the latest measured temperature of a thermometer.
    /// </summary>
    /// <param name="thermometerId">Id of the thermometer.</param>
    /// <returns>The temperature, or null if the thermometer hasn't reported one yet.</returns>
    public Temperature? GetTemp(uint thermometerId) =>
        Temperatures.TryGetValue(thermometerId, out Temperature temp) ? temp : null;

    /// <summary>
    /// Records a temperature measured by a thermometer.
    /// </summary>
    /// <param name="thermometerId">Id of the thermometer.</param>
    /// <param name="temp">The measured temperature.</param>
    internal void SetTemp(uint thermometerId, Temperature temp) =>
        ImmutableInterlocked.AddOrUpdate(ref temperatures, thermometerId, temp, (_, _) => temp);

    /// <summary>
    /// Records the power a board gives a temperature controller's heater.
    /// </summary>
    /// <param name="controllerId">Id of the temperature controller.</param>
    /// <param name="power">The power, from 0 to 1.</param>
    internal void SetHeaterPower(uint controllerId, double power) =>
        ImmutableInterlocked.AddOrUpdate(ref heaterPowers, controllerId, power, (_, _) => power);

    /// <summary>
    /// Records a status reported by a board.
    /// </summary>
    /// <param name="status">The reported status.</param>
    internal void SetBoardStatus(BoardStatus status) =>
        ImmutableInterlocked.AddOrUpdate(ref boardStatuses, status.CommunicatorId, status, (_, _) => status);

    /// <summary>
    /// Records the state a watched digital input reported.
    /// </summary>
    /// <param name="input">Key of the input.</param>
    /// <param name="active">True if the input is active.</param>
    internal void SetDigitalInput(IoDeviceKey input, bool active) =>
        ImmutableInterlocked.AddOrUpdate(ref digitalInputs, input, active, (_, _) => active);
}
