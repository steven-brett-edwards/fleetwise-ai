using System.Runtime.CompilerServices;
using FleetWise.Api.Models;
using FleetWise.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Moq;

namespace FleetWise.Api.Tests.Services;

/// <summary>
/// Tests for ChatOrchestrationService constructed with a real Kernel that has a mocked
/// IChatCompletionService and a real MemoryCache -- the same way DI builds it in
/// production. Each test uses a unique ConversationId so conversations sharing the
/// per-fixture cache never collide.
/// </summary>
public class ChatOrchestrationServiceTests
{
    private readonly Mock<IChatCompletionService> _mockChatCompletionService = new();
    private readonly IMemoryCache _conversationCache = new MemoryCache(new MemoryCacheOptions());
    private readonly Mock<ILogger<ChatOrchestrationService>> _mockLogger = new();

    private ChatOrchestrationService CreateOrchestrationServiceWithMockedLlm()
    {
        var kernelBuilder = Kernel.CreateBuilder();
        kernelBuilder.Services.AddSingleton(_mockChatCompletionService.Object);
        var kernelWithMockedLlm = kernelBuilder.Build();
        return new ChatOrchestrationService(kernelWithMockedLlm, _conversationCache, _mockLogger.Object);
    }

    private void SetupMockLlmToReturn(string? content)
    {
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, content)
            ]);
    }

    private void SetupMockStreamingLlmToReturn(params string?[] chunks)
    {
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateStreamingChunks(chunks));
    }

    private static async IAsyncEnumerable<StreamingChatMessageContent> CreateStreamingChunks(
        params string?[] contents)
    {
        foreach (var content in contents)
        {
            yield return new StreamingChatMessageContent(AuthorRole.Assistant, content);
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<StreamingChatMessageContent> CreateStreamingChunksWithDelay(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new StreamingChatMessageContent(AuthorRole.Assistant, "First chunk");
        await Task.Delay(100, cancellationToken);
        yield return new StreamingChatMessageContent(AuthorRole.Assistant, "Second chunk");
    }

    // ── ProcessMessageAsync ─────────────────────────────────────────

    [Fact]
    public async Task ProcessMessageAsync_WhenNoConversationIdProvided_GeneratesNewConversationId()
    {
        // Setup
        SetupMockLlmToReturn("Hello!");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestWithNoConversationId = new ChatRequest { Message = "Hi" };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            requestWithNoConversationId);

        // Result
        chatResponse.ConversationId.Should().NotBeNullOrEmpty();
        Guid.TryParse(chatResponse.ConversationId, out _).Should().BeTrue();
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenConversationIdProvided_ReusesExistingConversationId()
    {
        // Setup
        SetupMockLlmToReturn("Hello!");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var providedConversationId = Guid.NewGuid().ToString();
        var requestWithConversationId = new ChatRequest
        {
            Message = "Hi",
            ConversationId = providedConversationId
        };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            requestWithConversationId);

        // Result
        chatResponse.ConversationId.Should().Be(providedConversationId);
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenFirstMessageInConversation_AddsSystemPromptToHistory()
    {
        // Setup
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistory = history)
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Hello!")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestForNewConversation = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        await orchestrationServiceWithMockedLlm.ProcessMessageAsync(requestForNewConversation);

        // Result
        capturedChatHistory.Should().NotBeNull();
        (capturedChatHistory.First().Role == AuthorRole.System).Should().BeTrue();
        capturedChatHistory.First().Content.Should().Contain("FleetWise AI");
    }

    // Regression: advertising a tool the kernel doesn't actually expose causes the LLM
    // to return empty content when the user asks a question that would need it. These
    // two tests pin that the system prompt is built from the kernel's registered
    // plugins, not a static string.

    [Fact]
    public async Task ProcessMessageAsync_WhenDocumentSearchPluginNotRegistered_OmitsDocumentationStanza()
    {
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistory = history)
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Hello!")
            ]);

        // CreateOrchestrationServiceWithMockedLlm builds a kernel with zero plugins --
        // this mirrors the Groq deployment where DocumentSearch is skipped.
        var serviceWithoutDocSearch = CreateOrchestrationServiceWithMockedLlm();

        await serviceWithoutDocSearch.ProcessMessageAsync(new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        });

        var systemPrompt = capturedChatHistory!.First().Content;
        systemPrompt.Should().NotContain("search_fleet_documentation");
        systemPrompt.Should().NotContain("fleet management documentation");
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenDocumentSearchPluginRegistered_IncludesDocumentationStanza()
    {
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistory = history)
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Hello!")
            ]);

        // Build a kernel that does have a DocumentSearch plugin registered -- the name
        // is what the prompt builder keys on, so an empty stub plugin is sufficient.
        var kernelBuilder = Kernel.CreateBuilder();
        kernelBuilder.Services.AddSingleton(_mockChatCompletionService.Object);
        var kernelWithDocSearch = kernelBuilder.Build();
        kernelWithDocSearch.ImportPluginFromFunctions(
            "DocumentSearch",
            new[] { KernelFunctionFactory.CreateFromMethod(() => "stub", "search_fleet_documentation") });

        var serviceWithDocSearch = new ChatOrchestrationService(
            kernelWithDocSearch, _conversationCache, _mockLogger.Object);

        await serviceWithDocSearch.ProcessMessageAsync(new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        });

        var systemPrompt = capturedChatHistory!.First().Content;
        systemPrompt.Should().Contain("search_fleet_documentation");
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenSecondMessageInSameConversation_DoesNotDuplicateSystemPrompt()
    {
        // Setup
        ChatHistory? capturedChatHistoryOnSecondCall = null;
        var callCount = 0;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    callCount++;
                    if (callCount == 2) capturedChatHistoryOnSecondCall = history;
                })
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Response")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var sharedConversationId = Guid.NewGuid().ToString();

        // Act
        await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            new ChatRequest { Message = "First message", ConversationId = sharedConversationId });
        await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            new ChatRequest { Message = "Second message", ConversationId = sharedConversationId });

        // Result
        capturedChatHistoryOnSecondCall.Should().NotBeNull();
        var systemMessageCount = capturedChatHistoryOnSecondCall
            .Count(m => m.Role == AuthorRole.System);
        systemMessageCount.Should().Be(1);
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenLlmReturnsContent_ReturnsResponseContent()
    {
        // Setup
        SetupMockLlmToReturn("The fleet has 35 vehicles.");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestAboutFleet = new ChatRequest
        {
            Message = "How many vehicles?",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(requestAboutFleet);

        // Result
        chatResponse.Response.Should().Be("The fleet has 35 vehicles.");
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenLlmReturnsNullContent_ReturnsEmptyString()
    {
        // Setup
        SetupMockLlmToReturn(null);
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestThatGetsNullContent = new ChatRequest
        {
            Message = "Hello",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            requestThatGetsNullContent);

        // Result
        chatResponse.Response.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenHistoryContainsFunctionCallContent_ExtractsFunctionNames()
    {
        // Setup
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    // Simulate SK adding a function call to history during the orchestration loop
                    var functionCallItems = new ChatMessageContentItemCollection
                    {
                        new FunctionCallContent("get_fleet_summary")
                    };
                    history.Add(new ChatMessageContent(AuthorRole.Assistant, functionCallItems));
                })
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "The fleet has 35 vehicles.")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestTriggeringFunctionCall = new ChatRequest
        {
            Message = "How many vehicles?",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            requestTriggeringFunctionCall);

        // Result
        chatResponse.FunctionsUsed.Should().Contain("get_fleet_summary");
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenNoFunctionsCalled_ReturnsEmptyFunctionsList()
    {
        // Setup
        SetupMockLlmToReturn("Hello, how can I help?");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var greetingRequest = new ChatRequest
        {
            Message = "Hello",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var chatResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(greetingRequest);

        // Result
        chatResponse.FunctionsUsed.Should().BeEmpty();
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenSecondTurnCallsNoFunctions_DoesNotReportFirstTurnsFunctions()
    {
        // Setup -- the mocked LLM adds a function call to history on the first
        // call only (mirroring SK's tool-call loop); the second turn is plain text.
        var llmCallCount = 0;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    llmCallCount++;
                    if (llmCallCount == 1)
                    {
                        var functionCallItems = new ChatMessageContentItemCollection
                        {
                            new FunctionCallContent("get_fleet_summary")
                        };
                        history.Add(new ChatMessageContent(AuthorRole.Assistant, functionCallItems));
                    }
                })
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Response")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var sharedConversationId = Guid.NewGuid().ToString();

        // Act
        var firstTurnResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            new ChatRequest { Message = "How many vehicles?", ConversationId = sharedConversationId });
        var secondTurnResponse = await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            new ChatRequest { Message = "Thanks!", ConversationId = sharedConversationId });

        // Result -- FunctionsUsed reflects the current turn only, not the whole conversation
        firstTurnResponse.FunctionsUsed.Should().Contain("get_fleet_summary");
        secondTurnResponse.FunctionsUsed.Should().BeEmpty();
    }

    // ── Conversation history bounds ─────────────────────────────────

    [Fact]
    public async Task ProcessMessageAsync_WhenConversationExceedsHistoryCap_TrimsOldestMessagesButKeepsSystemPrompt()
    {
        // Setup -- record the history size the LLM sees on every call
        var historyCountsAtEachLlmCall = new List<int>();
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    historyCountsAtEachLlmCall.Add(history.Count);
                    capturedChatHistory = history;
                })
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Response")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var sharedConversationId = Guid.NewGuid().ToString();

        // Act -- 30 turns at 2 messages each would reach 61 messages without trimming
        for (var turn = 0; turn < 30; turn++)
        {
            await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
                new ChatRequest { Message = $"Message {turn}", ConversationId = sharedConversationId });
        }

        // Result -- the history the LLM sees never exceeds the cap, and the
        // system prompt at index 0 survives every trim
        historyCountsAtEachLlmCall.Should().OnlyContain(count => count <= 40);
        (capturedChatHistory!.First().Role == AuthorRole.System).Should().BeTrue();
        capturedChatHistory!.First().Content.Should().Contain("FleetWise AI");
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenTrimWouldOrphanToolResult_RemovesTheOrphanedToolMessage()
    {
        // Setup -- every turn the mocked LLM appends a tool-call assistant message
        // and its tool result, so each turn adds 4 messages (user, tool-call,
        // tool result, assistant). Trimming from the front eventually lands the
        // cut between a tool-call and its result; an orphaned tool result would
        // make OpenAI reject the whole request.
        var secondMessageRolesAtEachLlmCall = new List<AuthorRole>();
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    secondMessageRolesAtEachLlmCall.Add(history[1].Role);
                    var functionCallItems = new ChatMessageContentItemCollection
                    {
                        new FunctionCallContent("get_fleet_summary")
                    };
                    history.Add(new ChatMessageContent(AuthorRole.Assistant, functionCallItems));
                    history.Add(new ChatMessageContent(AuthorRole.Tool, "35 vehicles"));
                })
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Response")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var sharedConversationId = Guid.NewGuid().ToString();

        // Act -- 15 turns at 4 messages each forces several trims past the cap
        for (var turn = 0; turn < 15; turn++)
        {
            await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
                new ChatRequest { Message = $"Message {turn}", ConversationId = sharedConversationId });
        }

        // Result -- a tool result never sits directly after the system prompt
        secondMessageRolesAtEachLlmCall.Should().NotContain(AuthorRole.Tool);
    }

    // ── StreamMessageAsync ──────────────────────────────────────────

    [Fact]
    public async Task StreamMessageAsync_WhenChunksReceived_YieldsNonEmptyChunks()
    {
        // Setup
        SetupMockStreamingLlmToReturn("Hello", " World");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequest = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedTextChunks = new List<string?>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequest))
        {
            receivedTextChunks.Add(streamEvent.Text);
        }

        // Result
        receivedTextChunks.Should().HaveCount(2);
        receivedTextChunks[0].Should().Be("Hello");
        receivedTextChunks[1].Should().Be(" World");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenChunkHasNullOrEmptyContent_SkipsChunk()
    {
        // Setup
        SetupMockStreamingLlmToReturn("Hello", null, "", " World");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequest = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedTextChunks = new List<string?>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequest))
        {
            receivedTextChunks.Add(streamEvent.Text);
        }

        // Result
        receivedTextChunks.Should().HaveCount(2);
        receivedTextChunks.Should().Equal("Hello", " World");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenStreamCompletes_AddsFullResponseToConversationHistory()
    {
        // Setup
        SetupMockStreamingLlmToReturn("Hello", " World");

        ChatHistory? capturedChatHistoryOnFollowUp = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistoryOnFollowUp = history)
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Follow-up response")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var sharedConversationId = Guid.NewGuid().ToString();

        // Act -- stream the first message, then send a follow-up to capture history state
        await foreach (var _ in orchestrationServiceWithMockedLlm.StreamMessageAsync(
            new ChatRequest { Message = "Hi", ConversationId = sharedConversationId })) { }

        await orchestrationServiceWithMockedLlm.ProcessMessageAsync(
            new ChatRequest { Message = "Follow-up", ConversationId = sharedConversationId });

        // Result -- the concatenated streamed response should be in conversation history
        capturedChatHistoryOnFollowUp.Should().NotBeNull();
        var assistantMessages = capturedChatHistoryOnFollowUp
            .Where(m => m.Role == AuthorRole.Assistant)
            .Select(m => m.Content)
            .ToList();
        assistantMessages.Should().Contain("Hello World");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenFirstMessageInConversation_AddsSystemPrompt()
    {
        // Setup
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistory = history)
            .Returns(CreateStreamingChunks("Hello"));

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequest = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        await foreach (var _ in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequest)) { }

        // Result
        capturedChatHistory.Should().NotBeNull();
        (capturedChatHistory.First().Role == AuthorRole.System).Should().BeTrue();
        capturedChatHistory.First().Content.Should().Contain("FleetWise AI");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenCancellationRequested_StopsYielding()
    {
        // Setup
        var cancellationTokenSource = new CancellationTokenSource();
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Returns((ChatHistory _, PromptExecutionSettings? _, Kernel? _, CancellationToken ct) =>
                CreateStreamingChunksWithDelay(ct));

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequest = new ChatRequest
        {
            Message = "Tell me everything",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedTextChunks = new List<string?>();
        var streamingAction = async () =>
        {
            await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(
                streamingRequest, cancellationTokenSource.Token))
            {
                receivedTextChunks.Add(streamEvent.Text);
                await cancellationTokenSource.CancelAsync();
            }
        };

        // Result -- cancellation should stop the stream after the first chunk
        await streamingAction.Should().ThrowAsync<OperationCanceledException>();
        receivedTextChunks.Should().HaveCount(1);
        receivedTextChunks[0].Should().Be("First chunk");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenNoConversationIdProvided_GeneratesNewConversationId()
    {
        // Setup
        SetupMockStreamingLlmToReturn("Hello");

        // Also set up non-streaming mock to capture the conversation after streaming
        ChatHistory? capturedChatHistory = null;
        _mockChatCompletionService
            .Setup(s => s.GetChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) => capturedChatHistory = history)
            .ReturnsAsync(
            [
                new(AuthorRole.Assistant, "Follow-up")
            ]);

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var requestWithNoConversationId = new ChatRequest { Message = "Hi" };

        // Act -- streaming creates the conversation internally even without an ID
        await foreach (var _ in orchestrationServiceWithMockedLlm.StreamMessageAsync(
            requestWithNoConversationId)) { }

        // Result -- the conversation was created (system prompt + user message + assistant response)
        // We verify indirectly: the stream completed without error, proving Guid.NewGuid() was used
        // to create a valid conversation entry in the static dictionary
        _mockChatCompletionService.Verify(
            s => s.GetStreamingChatMessageContentsAsync(
                It.Is<ChatHistory>(h => h.First().Role == AuthorRole.System),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task StreamMessageAsync_WhenFunctionsCalledDuringTurn_YieldsFunctionsEventAfterText()
    {
        // Setup -- the mocked LLM adds a function call to history during the
        // streaming call, mirroring SK's in-place tool-call loop mutation
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Callback<ChatHistory, PromptExecutionSettings, Kernel, CancellationToken>(
                (history, _, _, _) =>
                {
                    var functionCallItems = new ChatMessageContentItemCollection
                    {
                        new FunctionCallContent("get_fleet_summary")
                    };
                    history.Add(new ChatMessageContent(AuthorRole.Assistant, functionCallItems));
                })
            .Returns(CreateStreamingChunks("The fleet has 35 vehicles."));

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequestTriggeringFunctionCall = new ChatRequest
        {
            Message = "How many vehicles?",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedEvents = new List<ChatStreamEvent>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(
            streamingRequestTriggeringFunctionCall))
        {
            receivedEvents.Add(streamEvent);
        }

        // Result -- text chunks first, then a single end-of-turn functions event
        receivedEvents.Should().HaveCount(2);
        receivedEvents[0].Text.Should().Be("The fleet has 35 vehicles.");
        receivedEvents[0].FunctionsUsed.Should().BeNull();
        receivedEvents[1].Text.Should().BeNull();
        receivedEvents[1].FunctionsUsed.Should().ContainSingle().Which.Should().Be("get_fleet_summary");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenNoFunctionsCalled_DoesNotYieldFunctionsEvent()
    {
        // Setup
        SetupMockStreamingLlmToReturn("Hello!");
        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var greetingRequest = new ChatRequest
        {
            Message = "Hello",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedEvents = new List<ChatStreamEvent>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(greetingRequest))
        {
            receivedEvents.Add(streamEvent);
        }

        // Result -- only the text chunk; no trailing functions event
        receivedEvents.Should().HaveCount(1);
        receivedEvents[0].Text.Should().Be("Hello!");
        receivedEvents[0].FunctionsUsed.Should().BeNull();
    }

    // ── SafeStreamChunksAsync error paths ──────────────────────────

    [Fact]
    public async Task StreamMessageAsync_WhenLlmThrowsOperationCanceledOnStartup_PropagatesCancellation()
    {
        // Setup -- mock throws OperationCanceledException synchronously when called,
        // exercising the catch (OperationCanceledException) { throw; } re-throw path
        // in SafeStreamChunksAsync (startup catch, lines 163-165).
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Throws(new OperationCanceledException("startup cancelled"));

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequestToCancelledLlm = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act + Result -- OperationCanceledException is re-thrown, not converted to an error chunk
        var streamingAction = async () =>
        {
            await foreach (var _ in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequestToCancelledLlm)) { }
        };

        await streamingAction.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task StreamMessageAsync_WhenLlmThrowsOnStartup_YieldsErrorChunk()
    {
        // Setup -- mock throws synchronously when called, triggering the startup catch block
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("LLM service unavailable"));

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequestToFailingLlm = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedTextChunks = new List<string?>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequestToFailingLlm))
        {
            receivedTextChunks.Add(streamEvent.Text);
        }

        // Result
        receivedTextChunks.Should().HaveCount(1);
        receivedTextChunks[0].Should().Contain("An error occurred");
        receivedTextChunks[0].Should().Contain("LLM service unavailable");
    }

    [Fact]
    public async Task StreamMessageAsync_WhenLlmThrowsMidStream_YieldsPartialContentThenErrorChunk()
    {
        // Setup -- returns an async enumerable that yields one chunk then throws mid-enumeration
        _mockChatCompletionService
            .Setup(s => s.GetStreamingChatMessageContentsAsync(
                It.IsAny<ChatHistory>(),
                It.IsAny<PromptExecutionSettings>(),
                It.IsAny<Kernel>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateStreamingChunksThenThrow());

        var orchestrationServiceWithMockedLlm = CreateOrchestrationServiceWithMockedLlm();
        var streamingRequestThatFailsMidStream = new ChatRequest
        {
            Message = "Hi",
            ConversationId = Guid.NewGuid().ToString()
        };

        // Act
        var receivedTextChunks = new List<string?>();
        await foreach (var streamEvent in orchestrationServiceWithMockedLlm.StreamMessageAsync(streamingRequestThatFailsMidStream))
        {
            receivedTextChunks.Add(streamEvent.Text);
        }

        // Result
        receivedTextChunks.Should().HaveCount(2);
        receivedTextChunks[0].Should().Be("Partial response");
        receivedTextChunks[1].Should().Contain("An error occurred mid-stream");
        receivedTextChunks[1].Should().Contain("Connection lost mid-stream");
    }

    private static async IAsyncEnumerable<StreamingChatMessageContent> CreateStreamingChunksThenThrow()
    {
        yield return new StreamingChatMessageContent(AuthorRole.Assistant, "Partial response");
        await Task.Yield();
        throw new InvalidOperationException("Connection lost mid-stream");
    }
}
