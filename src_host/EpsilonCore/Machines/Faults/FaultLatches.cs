using System.Collections.Immutable;

namespace EpsilonCore.Machines.Faults;

/// <summary>
/// A fault that has been detected and not cleared yet.
/// </summary>
/// <param name="Type">The kind of fault.</param>
/// <param name="Message">What happened, for the user.</param>
/// <param name="DetectedAtHostSeconds">Host time when the fault was detected, in seconds since the host started.</param>
public record LatchedFault(FaultType Type, string Message, double DetectedAtHostSeconds);

/// <summary>
/// The faults a <see cref="Machine"/> has detected and not cleared. Latches are sticky: they are never reverted when
/// commands are discarded, and are removed only by a <see cref="Commands.ImmediateCommands.ClearFaultsImmediateCommand"/>.
/// The machine's queue stays stopped while any latch is set.
/// Thread safe: writers swap in a new immutable dictionary, so readers never block and always see a consistent snapshot.
/// </summary>
public class FaultLatches
{
    private ImmutableDictionary<FaultType, LatchedFault> active = ImmutableDictionary<FaultType, LatchedFault>.Empty;

    /// <summary>
    /// The faults that are latched, keyed by type. If a fault type is detected again before it is cleared, the first
    /// detection is kept because it is usually the cause.
    /// </summary>
    public IImmutableDictionary<FaultType, LatchedFault> Active => Volatile.Read(ref active);

    /// <summary>
    /// True if any fault is latched.
    /// </summary>
    public bool Any => Active.Count > 0;

    /// <summary>
    /// Returns true if a fault of the given type is latched.
    /// </summary>
    /// <param name="faultType">The fault type to check.</param>
    /// <returns>True if the fault type is latched.</returns>
    public bool IsLatched(FaultType faultType) => Active.ContainsKey(faultType);

    /// <summary>
    /// Latches a fault. Does nothing if a fault of the same type is already latched.
    /// </summary>
    /// <param name="fault">The detected fault.</param>
    /// <returns>True if the fault was latched, false if its type was already latched.</returns>
    internal bool Latch(LatchedFault fault) => ImmutableInterlocked.TryAdd(ref active, fault.Type, fault);

    /// <summary>
    /// Clears the latches of the given fault types. Types that aren't latched are ignored.
    /// </summary>
    /// <param name="faultTypes">The fault types to clear.</param>
    internal void Clear(IEnumerable<FaultType> faultTypes)
    {
        foreach (FaultType faultType in faultTypes)
            ImmutableInterlocked.TryRemove(ref active, faultType, out _);
    }
}
