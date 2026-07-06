using System.Runtime.CompilerServices;
using FleetWise.Api.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace FleetWise.Api.Services;

public class ChatOrchestrationService(
    Kernel kernel,
    IMemoryCache conversationCache,
    ILogger<ChatOrchestrationService> logger) : IChatOrchestrationService
{
    private const string BaseSystemPrompt =
        """
        You are FleetWise AI, an intelligent fleet management assistant for a municipal vehicle fleet.
        You have access to real-time fleet data through function calling. ALWAYS use your available
        functions to query actual data before answering -- never guess or fabricate fleet information.
        Be concise, professional, and helpful. When presenting data, format it clearly.
        If a user asks a follow-up question, use context from the conversation to understand what
        they are referring to.
        Use your live data functions for questions about specific vehicles, work orders, costs, and fleet status.
        """;

    // Appended only when the DocumentSearch plugin is actually registered (i.e. when an
    // embedding generator is available). Advertising `search_fleet_documentation` in a
    // deployment that lacks it causes the LLM to emit empty responses whenever a user
    // asks a policy/doc question -- the model tries to call a tool that isn't in its
    // tool list and just... stops. Building the prompt from what's actually wired up
    // avoids that failure mode.
    private const string DocumentationStanza =
        """
        You also have access to fleet management documentation covering policies, procedures, and SOPs.
        Use `search_fleet_documentation` for policy questions, how-to procedures, and compliance guidance.
        Combine live-data and documentation tools when appropriate.
        """;

    private const string DocumentSearchPluginName = "DocumentSearch";

    // Bounds for conversation state on a public demo instance: abandoned
    // conversations expire from the cache, and each history is trimmed so
    // memory and per-turn token cost can't grow without limit.
    // ponytail: count-based trim; switch to token budgeting if context overflows matter
    private const int MaxHistoryMessages = 40;
    private static readonly TimeSpan ConversationLifetime = TimeSpan.FromMinutes(30);

    private string BuildSystemPrompt()
    {
        var hasDocumentSearch = kernel.Plugins.Any(p => p.Name == DocumentSearchPluginName);
        return hasDocumentSearch
            ? BaseSystemPrompt + "\n" + DocumentationStanza
            : BaseSystemPrompt;
    }

    // Conversation state -- keyed by conversation ID with sliding expiration,
    // holds the full chat history so follow-up questions like "Which of those
    // are diesel?" work correctly.
    private ChatHistory GetOrCreateHistory(string conversationId)
    {
        return conversationCache.GetOrCreate($"conversation:{conversationId}", entry =>
        {
            entry.SlidingExpiration = ConversationLifetime;
            var history = new ChatHistory();
            history.AddSystemMessage(BuildSystemPrompt());
            return history;
        })!;
    }

    /// <summary>
    /// Drops the oldest turns once the history exceeds <see cref="MaxHistoryMessages"/>.
    /// The system prompt at index 0 is always kept, and trimming never leaves an
    /// orphaned tool-result message at the front -- OpenAI rejects a `tool` message
    /// whose preceding assistant tool-calls message is missing.
    /// </summary>
    private static void TrimHistory(ChatHistory history)
    {
        while (history.Count > MaxHistoryMessages)
        {
            history.RemoveAt(1);
        }

        // TrimHistory runs right after the user message is appended, so index 1
        // always exists and the final message is never a tool result -- this
        // loop is guaranteed to terminate before running off the end.
        while (history[1].Role == AuthorRole.Tool)
        {
            history.RemoveAt(1);
        }
    }

    // Extracts which functions the LLM called during the current turn by inspecting
    // the FunctionCallContent items SK appended to the history after `turnStartIndex`
    // (messages before that index belong to earlier turns).
    private static List<string> ExtractFunctionsUsedSince(ChatHistory history, int turnStartIndex)
    {
        return history
            .Skip(turnStartIndex)
            .SelectMany(m => m.Items.OfType<FunctionCallContent>())
            .Select(fc => fc.FunctionName)
            .Distinct()
            .ToList();
    }

    public async Task<ChatResponse> ProcessMessageAsync(ChatRequest request)
    {
        var conversationId = request.ConversationId ?? Guid.NewGuid().ToString();
        var history = GetOrCreateHistory(conversationId);

        history.AddUserMessage(request.Message);
        TrimHistory(history);
        var turnStartIndex = history.Count;

        var chatCompletionService = kernel.GetRequiredService<IChatCompletionService>();
        var executionSettings = new OpenAIPromptExecutionSettings
        {
            FunctionChoiceBehavior = FunctionChoiceBehavior.Auto()
        };

        logger.LogInformation("Processing message for conversation {ConversationId}", conversationId);

        var response = await chatCompletionService.GetChatMessageContentAsync(
            history,
            executionSettings,
            kernel);

        history.AddAssistantMessage(response.Content ?? string.Empty);

        var functionsUsed = ExtractFunctionsUsedSince(history, turnStartIndex);

        logger.LogInformation("Conversation {ConversationId}: used functions [{Functions}]",
            conversationId, string.Join(", ", functionsUsed));

        return new ChatResponse
        {
            Response = response.Content ?? string.Empty,
            ConversationId = conversationId,
            FunctionsUsed = functionsUsed
        };
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamMessageAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var conversationId = request.ConversationId ?? Guid.NewGuid().ToString();
        var history = GetOrCreateHistory(conversationId);

        history.AddUserMessage(request.Message);
        TrimHistory(history);
        var turnStartIndex = history.Count;

        var chatCompletionService = kernel.GetRequiredService<IChatCompletionService>();
        var executionSettings = new OpenAIPromptExecutionSettings
        {
            FunctionChoiceBehavior = FunctionChoiceBehavior.Auto()
        };

        logger.LogInformation(
            "Streaming message for conversation {ConversationId} (history depth: {Depth})",
            conversationId,
            history.Count);

        // GetStreamingChatMessageContentsAsync returns chunks as they arrive.
        // SK handles the function calling loop internally; tool calls execute
        // before text chunks start flowing. SK mutates the `history` object in
        // place as it runs the tool-call loop (appending assistant tool_calls
        // messages and tool results), but it does NOT append the final streamed
        // assistant text -- we accumulate that ourselves below.
        var chunks = SafeStreamChunksAsync(chatCompletionService, history, executionSettings, conversationId, cancellationToken);

        var fullResponse = new System.Text.StringBuilder();
        await foreach (var chunk in chunks.WithCancellation(cancellationToken))
        {
            fullResponse.Append(chunk);
            yield return new ChatStreamEvent(Text: chunk);
        }

        if (fullResponse.Length > 0)
        {
            history.AddAssistantMessage(fullResponse.ToString());
        }

        // End-of-turn metadata: which kernel functions the LLM called. SK added
        // the FunctionCallContent items to `history` during the tool-call loop,
        // so they sit after turnStartIndex.
        var functionsUsed = ExtractFunctionsUsedSince(history, turnStartIndex);
        if (functionsUsed.Count > 0)
        {
            logger.LogInformation("Conversation {ConversationId}: used functions [{Functions}]",
                conversationId, string.Join(", ", functionsUsed));
            yield return new ChatStreamEvent(FunctionsUsed: functionsUsed);
        }
    }

    // Wraps the streaming call so that any exception thrown by the LLM connector
    // (e.g. Groq rejecting a malformed tool-call history, rate limits, timeouts)
    // is logged with full context and surfaced to the client as a plain-text
    // error chunk instead of tearing down the HTTP response with an unhandled
    // exception. Terminating mid-stream strips the CORS headers the browser
    // needs, so the client sees a spurious CORS error instead of the real cause.
    private async IAsyncEnumerable<string> SafeStreamChunksAsync(
        IChatCompletionService chatCompletionService,
        ChatHistory history,
        OpenAIPromptExecutionSettings executionSettings,
        string conversationId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerator<StreamingChatMessageContent>? enumerator = null;
        string? startupError = null;
        try
        {
            enumerator = chatCompletionService
                .GetStreamingChatMessageContentsAsync(history, executionSettings, kernel, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start streaming for conversation {ConversationId}", conversationId);
            startupError = ex.Message;
        }

        if (startupError is not null)
        {
            yield return $"\n\n*An error occurred: {startupError}*";
            yield break;
        }

        var e = enumerator!;
        try
        {
            while (true)
            {
                StreamingChatMessageContent? chunk;
                string? midStreamError = null;
                try
                {
                    if (!await e.MoveNextAsync())
                    {
                        yield break;
                    }
                    chunk = e.Current;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error streaming chunk for conversation {ConversationId}", conversationId);
                    midStreamError = ex.Message;
                    chunk = null;
                }

                if (midStreamError is not null)
                {
                    yield return $"\n\n*An error occurred mid-stream: {midStreamError}*";
                    yield break;
                }

                if (!string.IsNullOrEmpty(chunk!.Content))
                {
                    yield return chunk.Content!;
                }
            }
        }
        finally
        {
            await e.DisposeAsync();
        }
    }
}
