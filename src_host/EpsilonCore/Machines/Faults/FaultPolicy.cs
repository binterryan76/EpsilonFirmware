using System.Collections.Immutable;

namespace EpsilonCore.Machines.Faults;

/// <summary>
/// Which <see cref="FaultType"/>s may be cleared automatically, for example by a trigger, instead of only by a person.
/// Part of the immutable <see cref="MachineStatePredicted"/> and changed with a
/// <see cref="Commands.SetupCommands.SetFaultPolicyCommand"/>.
/// The <see cref="Default"/> policy is cautious: only faults that can't leave hardware in a dangerous state may be
/// cleared automatically.
/// </summary>
/// <param name="AutoClearable">The fault types that may be cleared automatically.</param>
public record FaultPolicy(IImmutableSet<FaultType> AutoClearable)
{
    /// <summary>
    /// The cautious default policy. Only <see cref="FaultType.CommandInvalid"/> may be cleared automatically, because it
    /// is found on the host before anything is sent to a board.
    /// </summary>
    public static FaultPolicy Default { get; } = new(ImmutableHashSet.Create(FaultType.CommandInvalid));

    /// <summary>
    /// Returns true if faults of the given type may be cleared automatically.
    /// </summary>
    /// <param name="faultType">The fault type to check.</param>
    /// <returns>True if the fault type may be cleared automatically.</returns>
    public bool CanAutoClear(FaultType faultType) => AutoClearable.Contains(faultType);

    /// <summary>
    /// Returns a copy of this policy with the given fault type allowed or not allowed to be cleared automatically.
    /// </summary>
    /// <param name="faultType">The fault type to change.</param>
    /// <param name="autoClearable">True to allow the fault type to be cleared automatically.</param>
    /// <returns>The changed policy.</returns>
    public FaultPolicy With(FaultType faultType, bool autoClearable) =>
        new(autoClearable ? AutoClearable.Add(faultType) : AutoClearable.Remove(faultType));
}
