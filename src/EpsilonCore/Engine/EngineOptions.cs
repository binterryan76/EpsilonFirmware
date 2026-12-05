using EpsilonCore.Helpers;

namespace EpsilonCore.Engine;

/// <summary>
/// Settings for an <see cref="EpsilonEngine"/>'s threads, fixed when the engine is created.
/// </summary>
public sealed record EngineOptions
{
    /// <summary>
    /// The defaults: <see cref="Constants.DEFAULT_PLANNER_WORKER_COUNT"/> workers and a pinned I/O thread.
    /// </summary>
    public static EngineOptions Default { get; } = new();

    /// <summary>
    /// Number of <see cref="Planner"/> worker threads. Values below 1 mean
    /// <see cref="Constants.DEFAULT_PLANNER_WORKER_COUNT"/>.
    /// </summary>
    public int PlannerWorkerCount { get; init; } = Constants.DEFAULT_PLANNER_WORKER_COUNT;

    /// <summary>
    /// Whether the <see cref="IoManager"/> thread is pinned to the last logical processor. It always runs at
    /// <see cref="ThreadPriority.Highest"/>. Pinning is skipped where the operating system doesn't support it.
    /// </summary>
    public bool PinIoThread { get; init; } = true;

    /// <summary>
    /// <see cref="PlannerWorkerCount"/>, or <see cref="Constants.DEFAULT_PLANNER_WORKER_COUNT"/> if it is below 1.
    /// </summary>
    public int EffectivePlannerWorkerCount =>
        PlannerWorkerCount >= 1 ? PlannerWorkerCount : Constants.DEFAULT_PLANNER_WORKER_COUNT;
}
