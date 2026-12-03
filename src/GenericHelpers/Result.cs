using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;

namespace GenericHelpers;

/// <summary>
/// Represents the result of an operation that returns no value: either success, or an error that contains an exception.
/// Use it as the return type of void functions that may fail. The default value is a success.
/// </summary>
public readonly record struct Result
{
    private readonly Exception? exception;

    /// <summary>
    /// A successful result.
    /// </summary>
    public static Result Success => default;

#pragma warning disable CS8603 // Possible null reference return.
    /// <summary>
    /// Returns the exception of the result if unsuccessful.
    /// </summary>
    /// <exception cref="NullReferenceException">Thrown if the result is a success.</exception>
    public readonly Exception? Exception => exception ?? throw new NullReferenceException("Result is success and has no exception");
#pragma warning restore CS8603 // Possible null reference return.

    /// <summary>
    /// Returns true if result was successful.
    /// </summary>
    [MemberNotNullWhen(false, nameof(Exception))]
    public readonly bool IsSuccess => exception is null;

    /// <summary>
    /// Returns true if result was unsuccessful.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Exception))]
    public readonly bool IsError => exception is not null;

    /// <summary>
    /// Constructs an unsuccessful result.
    /// </summary>
    /// <param name="exception">The exception that describes the error.</param>
    public Result(Exception exception)
    {
        this.exception = exception;
    }

    /// <summary>
    /// Automatically converts <see cref="System.Exception"/> to an error <see cref="Result"/> for easy return.
    /// </summary>
    /// <param name="ex">The exception that describes the error.</param>
    /// <returns>An error result containing <paramref name="ex"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [Pure]
    public static implicit operator Result(Exception ex)
    {
        return new Result(ex);
    }

    /// <summary>
    /// Runs <paramref name="action"/> and captures any exception it throws as an error result.
    /// </summary>
    /// <param name="action">The action to run.</param>
    /// <returns><see cref="Success"/> if <paramref name="action"/> completed, otherwise an error containing the thrown exception.</returns>
    public static Result Try(Action action)
    {
        try
        {
            action();
            return Success;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <inheritdoc/>
    [Pure]
    public override readonly string ToString()
    {
        return IsSuccess ? "Success" : Exception.ToString();
    }

    /// <summary>
    /// Returns <paramref name="Succ"/>() if successful
    /// otherwise returns <paramref name="Fail"/>(<see cref="Exception"/>).
    /// </summary>
    /// <typeparam name="R">The type returned by both branches.</typeparam>
    /// <param name="Succ">Called if the result is a success.</param>
    /// <param name="Fail">Called with the exception if the result is an error.</param>
    /// <returns>The value returned by whichever branch was called.</returns>
    [Pure]
    public R Match<R>(Func<R> Succ, Func<Exception, R> Fail)
    {
        return IsSuccess ? Succ() : Fail(Exception);
    }

    /// <summary>
    /// Converts this result to a <see cref="Result{T}"/> by calling <paramref name="f"/> if successful.
    /// </summary>
    /// <typeparam name="B">The value type of the new result.</typeparam>
    /// <param name="f">Produces the value if the result is a success.</param>
    /// <returns>A successful result containing <paramref name="f"/>() or an error containing <see cref="Exception"/>.</returns>
    [Pure]
    public Result<B> Map<B>(Func<B> f)
    {
        return IsSuccess ? new Result<B>(f()) : new Result<B>(Exception);
    }

    /// <summary>
    /// Converts this result to a <see cref="Result{T}"/> by calling <paramref name="f"/> asynchronously if successful.
    /// </summary>
    /// <typeparam name="B">The value type of the new result.</typeparam>
    /// <param name="f">Produces the value if the result is a success.</param>
    /// <returns>A successful result containing the awaited <paramref name="f"/>() or an error containing <see cref="Exception"/>.</returns>
    [Pure]
    public async Task<Result<B>> MapAsync<B>(Func<Task<B>> f)
    {
        return IsSuccess ? new Result<B>(await f()) : new Result<B>(Exception);
    }
}

/// <summary>
/// Represents a result which may either be successful and contain a value or an error and contain an exception.
/// </summary>
/// <typeparam name="T"></typeparam>
public readonly record struct Result<T>
{
    private readonly Exception? exception;
    private readonly T? value;

#pragma warning disable CS8603 // Possible null reference return.
    /// <summary>
    /// Returns the exception of the result if unsuccessful.
    /// </summary>
    /// <exception cref="NullReferenceException"/>
    public readonly Exception? Exception => exception ?? throw new NullReferenceException("Result is success and has no exception");

    /// <summary>
    /// Returns the success value of the result if successful.
    /// </summary>
    /// <exception cref="NullReferenceException"/>
    public readonly T? Value => value ?? throw new NullReferenceException("Result is an error and has no value");

#pragma warning restore CS8603 // Possible null reference return.

    /// <summary>
    /// Returns true if result was successful.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Exception))]
    public bool IsSuccess { get; }

    /// <summary>
    /// Returns true if result was unsuccessful.
    /// </summary>
    [MemberNotNullWhen(false, nameof(Value))]
    [MemberNotNullWhen(true, nameof(Exception))]
    public readonly bool IsError => !IsSuccess;

    /// <summary>
    /// Constructs an unsuccessful result.
    /// </summary>
    /// <param name="exception"></param>
    public Result(Exception exception)
    {
        this.exception = exception;
        IsSuccess = false;
    }

    /// <summary>
    /// Constructs a successful result.
    /// </summary>
    /// <param name="value"></param>
    public Result(T value)
    {
        this.value = value;
        IsSuccess = true;
    }

    /// <summary>
    /// Automatically converts <see cref="{T}"/> to <see cref="Result{T}"/> for easy return.
    /// </summary>
    /// <param name="value"></param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [Pure]
    public static implicit operator Result<T>(T value)
    {
        return new Result<T>(value);
    }

    /// <summary>
    /// Automatically converts <see cref="System.Exception"/> to <see cref="Result{T}"/> for easy return.
    /// </summary>
    /// <param name="ex"></param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [Pure]
    public static implicit operator Result<T>(Exception ex)
    {
        return new Result<T>(ex);
    }

    /// <inheritdoc/>
    [Pure]
    public override readonly string ToString()
    {
        if (IsSuccess)
            return Value.ToString() ?? "(null)";
        else
            return Exception.ToString();
    }

    /// <inheritdoc/>
    [Pure]
    public override int GetHashCode()
    {
        return IsSuccess ? Value.GetHashCode() : Exception.GetHashCode();
    }

    /// <summary>
    /// Returns <paramref name="Succ"/>(<see cref="Value"/>) if successful
    /// otherwise returns <paramref name="Fail"/>(<see cref="Value"/>).
    /// </summary>
    /// <typeparam name="R"></typeparam>
    /// <param name="Succ"></param>
    /// <param name="Fail"></param>
    /// <returns></returns>
    [Pure]
    public R Match<R>(Func<T, R> Succ, Func<Exception, R> Fail)
    {
        return IsSuccess ? Succ(Value) : Fail(Exception);
    }

    [Pure]
    internal OptionalResult<T> ToOptional()
    {
        return IsSuccess ? new OptionalResult<T>(Value) : new OptionalResult<T>(Exception);
    }

    /// <summary>
    /// Converts a result of one type to a result of another.
    /// </summary>
    /// <typeparam name="B"></typeparam>
    /// <param name="f"></param>
    /// <returns></returns>
    [Pure]
    public Result<B> Map<B>(Func<T, B> f)
    {
        return IsSuccess ? new Result<B>(f(Value)) : new Result<B>(Exception);
    }

    /// <summary>
    /// Converts a result of one type to a result of another asychronously.
    /// </summary>
    /// <typeparam name="B"></typeparam>
    /// <param name="f"></param>
    /// <returns></returns>
    [Pure]
    public async Task<Result<B>> MapAsync<B>(Func<T, Task<B>> f)
    {
        return IsSuccess ? new Result<B>(await f(Value)) : new Result<B>(Exception);
    }
}
