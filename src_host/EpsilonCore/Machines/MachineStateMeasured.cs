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
    private ImmutableDictionary<IoDeviceKey, double> outputValues = ImmutableDictionary<IoDeviceKey, double>.Empty;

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
    /// Latest value each output <see cref="IoDevice"/> was set to, from 0 to 1 (1 is on, also for an inverted
    /// <see cref="DigitalOutput"/>), keyed by its key: recorded when a <c>SET_PIN_OUTPUT</c> is sent and when a
    /// command with a <c>QUEUED_SET_PIN_OUTPUT</c> resolves, so it is the value the board acts on. Outputs not set since
    /// their board was last reset, reattached or restarted aren't here, and nor are temperature controlled ones (their
    /// board switches them).
    /// </summary>
    public IImmutableDictionary<IoDeviceKey, double> OutputValues => Volatile.Read(ref outputValues);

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

    /// <summary>
    /// Records the value an output device was set to.
    /// </summary>
    /// <param name="output">Key of the output.</param>
    /// <param name="value">Its value, from 0 to 1.</param>
    internal void SetOutputValue(IoDeviceKey output, double value) =>
        ImmutableInterlocked.AddOrUpdate(ref outputValues, output, value, (_, _) => value);

    /// <summary>
    /// Forgets the recorded states of digital inputs and the values of outputs, because their board no longer watches
    /// the inputs or may no longer hold the outputs (it was reset, reattached or restarted).
    /// </summary>
    /// <param name="devices">Keys of the devices to forget, or null to forget every device.</param>
    internal void ForgetIoDevices(IReadOnlyCollection<IoDeviceKey>? devices = null)
    {
        if (devices is null)
        {
            Volatile.Write(ref digitalInputs, ImmutableDictionary<IoDeviceKey, bool>.Empty);
            Volatile.Write(ref outputValues, ImmutableDictionary<IoDeviceKey, double>.Empty);
            return;
        }

        ImmutableInterlocked.Update(ref digitalInputs, inputs => inputs.RemoveRange(devices));
        ImmutableInterlocked.Update(ref outputValues, outputs => outputs.RemoveRange(devices));
    }
}
