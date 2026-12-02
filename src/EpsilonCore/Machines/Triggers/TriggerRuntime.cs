using System.Collections.Immutable;

namespace EpsilonCore.Machines.Triggers;

/// <summary>
/// The trigger thread's mutable bookkeeping for one trigger. It isn't part of the timeline: discarding queued commands
/// never resets a cooldown.
/// </summary>
internal class TriggerRuntimeEntry
{
    /// <summary>
    /// The <see cref="Trigger.Revision"/> this bookkeeping belongs to.
    /// </summary>
    public uint Revision { get; set; }

    /// <summary>
    /// Host time, in seconds, the trigger last fired.
    /// </summary>
    public double LastFiredAt { get; set; } = double.NegativeInfinity;

    /// <summary>
    /// Result of the last condition evaluation, for <see cref="TriggerMode.OnRisingEdge"/>.
    /// </summary>
    public bool LastConditionResult { get; set; }

    /// <summary>
    /// True once the trigger has fired, for <see cref="TriggerMode.Once"/>.
    /// </summary>
    public bool HasFired { get; set; }

    /// <summary>
    /// True if a fault in <see cref="Trigger.DisableOnFault"/> turned the trigger off.
    /// </summary>
    public bool DisabledByFault { get; set; }

    /// <summary>
    /// Host time, in seconds, a timer trigger next ticks, or null if it isn't running.
    /// </summary>
    public double? NextTickAt { get; set; }

    /// <summary>
    /// Resets everything that re-arming a trigger resets. The cooldown is kept.
    /// </summary>
    /// <param name="revision">The trigger's new revision.</param>
    public void Rearm(uint revision)
    {
        Revision = revision;
        LastConditionResult = false;
        HasFired = false;
        DisabledByFault = false;
        NextTickAt = null;
    }
}

/// <summary>
/// The trigger thread's bookkeeping for every trigger of a <see cref="Machine"/>, keyed by trigger id.
/// Only accessed from the trigger thread, so it isn't thread safe.
/// </summary>
internal class TriggerRuntime
{
    private readonly Dictionary<uint, TriggerRuntimeEntry> entries = [];

    /// <summary>
    /// Returns the bookkeeping for a trigger, creating it the first time the trigger is seen and re-arming it when the
    /// trigger has a newer <see cref="Trigger.Revision"/>.
    /// </summary>
    /// <param name="trigger">The trigger.</param>
    /// <returns>The trigger's bookkeeping.</returns>
    public TriggerRuntimeEntry Get(Trigger trigger)
    {
        if (!entries.TryGetValue(trigger.Id, out TriggerRuntimeEntry? entry))
        {
            entry = new TriggerRuntimeEntry { Revision = trigger.Revision };
            entries[trigger.Id] = entry;
        }
        else if (trigger.Revision > entry.Revision)
            entry.Rearm(trigger.Revision);

        return entry;
    }

    /// <summary>
    /// Forgets the bookkeeping of triggers that are no longer defined. Trigger ids are never reused, so a removed
    /// trigger's bookkeeping is never needed again.
    /// </summary>
    /// <param name="triggers">The triggers that are currently defined.</param>
    public void RemoveMissing(IImmutableDictionary<uint, Trigger> triggers)
    {
        if (entries.Keys.All(triggers.ContainsKey))
            return;

        foreach (uint id in entries.Keys.Where(id => !triggers.ContainsKey(id)).ToList())
            entries.Remove(id);
    }
}
