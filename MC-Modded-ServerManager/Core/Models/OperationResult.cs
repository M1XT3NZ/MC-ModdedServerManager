namespace MC_Modded_ServerManager.Core.Models;

public class OperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public Exception? Exception { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public static OperationResult Ok(string message = "") => new()
    {
        Success = true,
        Message = message
    };

    public static OperationResult Fail(string message, Exception? exception = null, IReadOnlyList<string>? warnings = null) => new()
    {
        Success = false,
        Message = message,
        Exception = exception,
        Warnings = warnings ?? Array.Empty<string>()
    };
}

public sealed class OperationResult<T> : OperationResult
{
    public T? Value { get; init; }

    public static OperationResult<T> Ok(T value, string message = "") => new()
    {
        Success = true,
        Message = message,
        Value = value
    };

    public new static OperationResult<T> Fail(string message, Exception? exception = null, IReadOnlyList<string>? warnings = null) => new()
    {
        Success = false,
        Message = message,
        Exception = exception,
        Warnings = warnings ?? Array.Empty<string>()
    };
}
