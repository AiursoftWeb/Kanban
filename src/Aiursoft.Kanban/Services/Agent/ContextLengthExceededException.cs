using System.Net;

namespace Aiursoft.Kanban.Services.Agent;

/// <summary>
/// Raised when an upstream LLM rejects a request because the prompt/messages exceed
/// the model's context length limit. Callers can catch this to shrink context and retry.
/// </summary>
public sealed class ContextLengthExceededException : HttpRequestException
{
    public ContextLengthExceededException(string message, HttpStatusCode statusCode = HttpStatusCode.BadRequest)
        : base(message, inner: null, statusCode: statusCode)
    {
    }

    public static bool IsContextLengthError(int statusCode, string? responseBody)
    {
        if (statusCode != (int)HttpStatusCode.BadRequest && statusCode != (int)HttpStatusCode.RequestEntityTooLarge)
        {
            return false;
        }

        return IsContextLengthErrorMessage(responseBody);
    }

    public static bool IsContextLengthErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("maximum context length", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("exceeds the context", StringComparison.OrdinalIgnoreCase)
            || message.Contains("reduce the length of the input prompt", StringComparison.OrdinalIgnoreCase)
            || (message.Contains("input_tokens", StringComparison.OrdinalIgnoreCase)
                && message.Contains("exceed", StringComparison.OrdinalIgnoreCase));
    }
}
