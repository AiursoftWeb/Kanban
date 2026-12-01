using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.Agent.Subagent;

namespace Aiursoft.Kanban.Services.BackgroundJobs;

/// <summary>
/// Retries report generation when the upstream LLM rejects a prompt for exceeding the
/// model's context window, shrinking both per-card details and card counts by 80% per step.
/// </summary>
internal static class ReportGenerationRetryHelper
{
    internal const double ContextShrinkFactor = 0.8;
    internal const int MaxContextOverflowRetries = 4;
    internal const int MinContextChars = 1_000;

    internal static async Task<SubagentExecutionResult> ExecuteWithContextShrinkAsync(
        ISubagent subagent,
        string userId,
        int initialMaxContextChars,
        Func<double, int, Task<string>> buildContextAsync,
        Func<string, string> buildPrompt,
        ILogger logger,
        CancellationToken ct = default)
    {
        var scale = 1.0;
        var maxContextChars = initialMaxContextChars;
        int? previousContextLength = null;
        SubagentExecutionResult? lastResult = null;

        for (var attempt = 0; attempt <= MaxContextOverflowRetries; attempt++)
        {
            var cardContext = await buildContextAsync(scale, maxContextChars);
            if (previousContextLength.HasValue && cardContext.Length >= previousContextLength.Value)
            {
                logger.LogError(
                    "Subagent {SubagentName} for user {UserId} still exceeded model context length and context could not be shrunk further (length={Length} chars): {Error}",
                    subagent.Name, userId, cardContext.Length, lastResult?.ErrorMessage);
                return lastResult!;
            }

            previousContextLength = cardContext.Length;
            var prompt = buildPrompt(cardContext);

            SubagentExecutionResult result;
            try
            {
                result = await subagent.ExecuteWithResultAsync(userId, prompt, ct);
            }
            catch (ContextLengthExceededException ex)
            {
                result = SubagentExecutionResult.Failure(
                    $"Subagent '{subagent.Name}' failed: {ex.Message}",
                    ex.Message,
                    contextLengthExceeded: true);
            }

            if (result.Succeeded || !result.ContextLengthExceeded)
            {
                return result;
            }

            lastResult = result;
            if (attempt == MaxContextOverflowRetries)
            {
                logger.LogError(
                    "Subagent {SubagentName} for user {UserId} exceeded model context length after {Attempts} attempt(s) (final context={Length} chars): {Error}",
                    subagent.Name, userId, attempt + 1, cardContext.Length, result.ErrorMessage);
                return result;
            }

            var nextScale = scale * ContextShrinkFactor;
            var scaledBudget = (int)Math.Floor(initialMaxContextChars * nextScale);
            var relativeBudget = (int)Math.Floor(cardContext.Length * ContextShrinkFactor);
            var nextMaxChars = Math.Max(MinContextChars, Math.Min(scaledBudget, relativeBudget));

            logger.LogWarning(
                "Subagent {SubagentName} for user {UserId} exceeded model context length on attempt {Attempt}/{MaxAttempts} (context={Length} chars, scale={Scale:P0}); shrinking to scale={NextScale:P0}, maxChars={NextMaxChars} and retrying",
                subagent.Name, userId, attempt + 1, MaxContextOverflowRetries + 1,
                cardContext.Length, scale, nextScale, nextMaxChars);

            scale = nextScale;
            maxContextChars = nextMaxChars;
        }

        return lastResult ?? SubagentExecutionResult.Failure(
            $"Subagent '{subagent.Name}' failed.",
            "Context shrink retry exhausted.",
            contextLengthExceeded: true);
    }

    internal static int ScaleLimit(int baseValue, double scale, int minValue)
    {
        if (scale >= 1.0)
        {
            return baseValue;
        }

        return Math.Max(minValue, (int)Math.Floor(baseValue * scale));
    }
}
