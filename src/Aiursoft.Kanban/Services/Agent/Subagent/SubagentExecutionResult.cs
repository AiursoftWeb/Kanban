namespace Aiursoft.Kanban.Services.Agent.Subagent;

/// <summary>
/// Structured outcome of a subagent execution so callers can distinguish
/// successful model output from LLM/runtime failures without inspecting raw text.
/// </summary>
public sealed record SubagentExecutionResult(
    bool Succeeded,
    string Output,
    string? ErrorMessage = null,
    bool ContextLengthExceeded = false)
{
    public static SubagentExecutionResult Success(string output) => new(true, output);

    public static SubagentExecutionResult Failure(
        string output,
        string errorMessage,
        bool contextLengthExceeded = false) =>
        new(false, output, errorMessage, contextLengthExceeded);
}
