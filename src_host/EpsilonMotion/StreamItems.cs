using EpsilonProtocol;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonMotion;

/// <summary>
/// One board stepper, as the <see cref="TrajectoryEncoder{TItem, TState}"/> sees it.
/// </summary>
/// <param name="Name">Its name, for errors.</param>
/// <param name="CommunicatorId">The communicator of the board that drives it.</param>
/// <param name="Slot">Its board stepper number on that board (0 to 7).</param>
/// <param name="MicrostepsPerUnit">Microsteps per meter (linear) or per radian (rotational) of its actuator.</param>
/// <param name="FitTolerance">How far its curves may stray from its smoothed motion, in microsteps.</param>
public sealed record StepperInfo(string Name, uint CommunicatorId, byte Slot, double MicrostepsPerUnit, double FitTolerance)
{
    /// <summary>
    /// The key the encoder tracks it by: its communicator id and board stepper.
    /// </summary>
    public (uint CommunicatorId, byte Stepper) Key => (CommunicatorId, Slot);
}

/// <summary>
/// One board stepper's planned (raw) motion during a move, sampled at the move's <see cref="MoveItem{TItem, TState}.Times"/>.
/// </summary>
/// <param name="Stepper">The stepper.</param>
/// <param name="SmoothTime">The window its motion is smoothed over instead of the machine's
/// <see cref="MotionConfig.SmoothTime"/> (an extruder's pressure advance smooth time), or null for the machine's.</param>
/// <param name="Shaper">Its input shaper, or null.</param>
/// <param name="PressureAdvance">How far ahead of its speed its position is pushed (pressure advance's K) during this
/// move, or zero.</param>
/// <param name="Positions">Its position at each of the move's times, in substeps
/// (<see cref="CurveFitter.SUBSTEPS_PER_MICROSTEP"/>) of the host's frame.</param>
/// <param name="Velocities">Its velocity at each of the move's times, in substeps per second. Only read while
/// <paramref name="PressureAdvance"/> is positive, so it may be empty otherwise.</param>
public sealed record StepperPath(
    StepperInfo Stepper,
    Duration? SmoothTime,
    InputShaper? Shaper,
    Duration PressureAdvance,
    ImmutableArray<double> Positions,
    ImmutableArray<double> Velocities);

/// <summary>
/// One item handed to the <see cref="TrajectoryEncoder{TItem, TState}"/>, in order: a <see cref="MoveItem{TItem, TState}"/>
/// or a <see cref="CommandItem{TItem, TState}"/>. The encoder doesn't look inside <typeparamref name="TItem"/> or
/// <typeparamref name="TState"/>: it hands them back in its <see cref="StreamEntry{TItem, TState}"/>s and reads
/// settings from the states through its <see cref="MotionConfig"/> function.
/// </summary>
/// <typeparam name="TItem">What the caller is placing in the stream (EpsilonCore passes its released commands).</typeparam>
/// <typeparam name="TState">The caller's machine state.</typeparam>
/// <param name="Item">The caller's item.</param>
/// <param name="Before">The machine the item starts from.</param>
/// <param name="After">The machine after it, or null if it doesn't change it.</param>
public abstract record StreamItem<TItem, TState>(TItem Item, TState Before, TState? After) where TState : class;

/// <summary>
/// A solved move: its board steppers' raw motion, and a point in the stream at its end.
/// </summary>
/// <typeparam name="TItem"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <typeparam name="TState"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <param name="Item"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="Before"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="After"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="Times">The times of the move's samples, in seconds from its start, in order: the first is 0 and the
/// last is its duration. A move with fewer than 2 has no motion.</param>
/// <param name="Steppers">Each board stepper's motion during the move, in the order the steppers should be
/// tracked.</param>
public sealed record MoveItem<TItem, TState>(
    TItem Item,
    TState Before,
    TState? After,
    ImmutableArray<double> Times,
    ImmutableArray<StepperPath> Steppers) : StreamItem<TItem, TState>(Item, Before, After) where TState : class;

/// <summary>
/// Anything that isn't a move: it is placed between two slices.
/// </summary>
/// <typeparam name="TItem"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <typeparam name="TState"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <param name="Item"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="Before"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="After"><inheritdoc cref="StreamItem{TItem, TState}"/></param>
/// <param name="Duration">How long it takes on the boards. Nothing moves while it runs.</param>
/// <param name="NeedsRest">True if the boards can't run it while the steppers move, so it waits until the motion has
/// settled.</param>
public sealed record CommandItem<TItem, TState>(
    TItem Item,
    TState Before,
    TState? After,
    Duration Duration,
    bool NeedsRest) : StreamItem<TItem, TState>(Item, Before, After) where TState : class;

/// <summary>
/// One entry of the stream the <see cref="TrajectoryEncoder{TItem, TState}"/> makes, in the order the boards run them: a
/// <see cref="PlacedEntry{TItem, TState}"/> or a <see cref="SliceEntry{TItem, TState}"/>.
/// </summary>
/// <typeparam name="TItem"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <typeparam name="TState"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
public abstract record StreamEntry<TItem, TState> where TState : class;

/// <summary>
/// An item at its place in the stream.
/// </summary>
/// <typeparam name="TItem"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <typeparam name="TState"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <param name="Item">The caller's item.</param>
/// <param name="IsMove">True for a move: it is a point in time on the stream, with no duration of its own.</param>
/// <param name="IsStreamBoundary">True if the stream can be planned again from right after it.</param>
/// <param name="Continuation">For a move at a stream boundary while the motion goes on, a copy of the encoder as it
/// stood right after it, to carry the motion on from there; otherwise null.</param>
public sealed record PlacedEntry<TItem, TState>(
    TItem Item,
    bool IsMove,
    bool IsStreamBoundary,
    TrajectoryEncoder<TItem, TState>? Continuation) : StreamEntry<TItem, TState> where TState : class;

/// <summary>
/// A slice of the motion: one queued <c>MOVE</c> per board with a stepper that moves, all covering the same stretch of
/// the encoder's clock. Never a stream boundary.
/// </summary>
/// <typeparam name="TItem"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <typeparam name="TState"><inheritdoc cref="StreamItem{TItem, TState}"/></typeparam>
/// <param name="Start">When it starts on the encoder's clock, in seconds.</param>
/// <param name="End">When it ends on the encoder's clock, in seconds.</param>
/// <param name="State">The machine during the slice: the one after the last item placed before it.</param>
/// <param name="Messages">The <c>MOVE</c> messages, one per board.</param>
/// <param name="SubstepsAtEnd">Where every tracked stepper ends, in substeps of the host's frame, by communicator id
/// and board stepper.</param>
public sealed record SliceEntry<TItem, TState>(
    double Start,
    double End,
    TState State,
    IReadOnlyList<BoardMessage> Messages,
    ImmutableDictionary<(uint CommunicatorId, byte Stepper), long> SubstepsAtEnd) : StreamEntry<TItem, TState> where TState : class;
