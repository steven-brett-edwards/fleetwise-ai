using System.ComponentModel.DataAnnotations;

namespace FleetWise.Api.Models;

public class ChatRequest
{
    // Cap the prompt size so a single request can't burn an outsized number of
    // LLM tokens -- [ApiController] model validation turns a violation into a 400.
    [MaxLength(2000)]
    public required string Message { get; set; }

    public string? ConversationId { get; set; }
}

public class ChatResponse
{
    public required string Response { get; set; }
    public required string ConversationId { get; set; }
    public List<string> FunctionsUsed { get; set; } = [];
}

/// <summary>
/// One event in a streaming chat response: either a text chunk
/// (<see cref="Text"/> set) or the end-of-turn list of kernel functions
/// the LLM called (<see cref="FunctionsUsed"/> set).
/// </summary>
public sealed record ChatStreamEvent(string? Text = null, IReadOnlyList<string>? FunctionsUsed = null);
