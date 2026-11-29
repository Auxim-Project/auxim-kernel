using Auxim.Core.Config;
using Auxim.Core.Runtime;
using Auxim.Core.State;
using Auxim.Core.Tools;
using Auxim.Tools;
using Xunit;

namespace Auxim.Core.Tests;

[Collection("VAFS environment")]
public sealed class SessionContextTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("auxim-session-context-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurnReceivesDetachedStructuredHistoryAndCommitsAfterCleanup(bool append)
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var calls = new List<ToolCallRequest> { new("call", "file.read", "{}") };
        session.Messages.Add(new AgentMessage("assistant", "") { ToolCalls = calls });
        session.Messages.Add(new AgentMessage("tool", "old") { ToolCallId = "call", Name = "file.read" });
        store.Save(session);
        var events = new List<RuntimeEvent>();
        string? tmp = null;
        bool? cleanedAtCompletion = null;
        int? persistedAtCompletion = null;
        AuximExecutionContext? execution = null;
        var registry = new ToolRegistry();
        var probe = new ToolDefinition("tmp", "test", "", (_, _) => throw new InvalidOperationException());
        registry.Register(probe with
        {
            ResourceViewBinder = view => probe with { Handler = (_, _) => Task.FromResult(view.ResolveToHostPath("/tmp")) },
        });
        var runtime = Runtime(new Runner(async (_, history, context) =>
        {
            execution = context;
            Assert.Equal(session.Id, context.SessionId);
            Assert.Equal("call", Assert.Single(history[0].ToolCalls!).Id);
            Assert.Equal("call", history[1].ToolCallId);
            Assert.Throws<NotSupportedException>(() => ((IList<AgentMessage>)history).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<ToolCallRequest>)history[0].ToolCalls!).Clear());
            tmp = await context.InvokeToolAsync("tmp", new Dictionary<string, object?>());
            Assert.Equal(2, store.TryLoad(session.Id)!.Messages.Count);
            return new AgentResult("answer", history);
        }), store, registry);
        var result = await runtime.ChatInContextAsync(new AuximChatRequest("prompt", AppendToSession: append),
            new AuximRuntimeOptions
            {
                EventSink = new DelegateRuntimeEventSink((value, _) =>
                {
                    events.Add(value);
                    if (value is RuntimeRunCompletedEvent)
                    {
                        cleanedAtCompletion = !Directory.Exists(tmp);
                        persistedAtCompletion = store.TryLoad(session.Id)!.Messages.Count;
                    }
                    return ValueTask.CompletedTask;
                }),
            });
        Assert.NotNull(execution);
        Assert.Equal(session.Id, result.SessionId);
        Assert.Equal(execution.RunId, result.RunId);
        Assert.All(events, value => Assert.Equal(execution.ExecutionId, value.ExecutionId));
        Assert.Equal(session.Id, Assert.Single(events.OfType<RuntimeRunStartedEvent>()).SessionId);
        Assert.Equal(session.Id, Assert.Single(events.OfType<RuntimeRunCompletedEvent>()).SessionId);
        Assert.Empty(events.OfType<RuntimeRunFailedEvent>());
        Assert.Equal(true, cleanedAtCompletion);
        Assert.Equal(append ? 4 : 2, persistedAtCompletion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedRunnerFailsWithoutFallingBack(bool contextOnly)
    {
        var store = new SessionStore(_root.FullName);
        var runtime = Runtime(new UnsupportedRunner(contextOnly), store);
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.ChatInContextAsync(new AuximChatRequest("prompt")));
        Assert.Empty(store.GetOrCreateCurrent().Messages);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task PostCommitCancellationAndTerminalFailurePreserveSuccess(bool legacy, bool append)
    {
        var store = new SessionStore(_root.FullName);
        using var cancellation = new CancellationTokenSource();
        var runtime = Runtime(new Runner((_, _, _) => Task.FromResult(new AgentResult("answer", []))), store);
        var events = new List<RuntimeEvent>();
        int? messagesAtCompletion = null;
        var options = new AuximRuntimeOptions
        {
            EventSink = new DelegateRuntimeEventSink((value, token) =>
            {
                events.Add(value);
                if (value is RuntimeRunCompletedEvent)
                {
                    Assert.False(token.IsCancellationRequested);
                    messagesAtCompletion = store.GetOrCreateCurrent().Messages.Count;
                    cancellation.Cancel();
                    throw new InvalidOperationException("terminal failure");
                }
                return ValueTask.CompletedTask;
            }),
        };
        var result = legacy
            ? await runtime.ChatAsync(new AuximChatRequest("prompt", AppendToSession: append), options, cancellation.Token)
            : await runtime.ChatInContextAsync(new AuximChatRequest("prompt", AppendToSession: append), options, cancellation.Token);
        Assert.Equal("answer", result.FinalResponse);
        Assert.Single(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Empty(events.OfType<RuntimeRunFailedEvent>());
        Assert.Equal(append ? 2 : 0, store.GetOrCreateCurrent().Messages.Count);
        Assert.Equal(append ? 2 : 0, messagesAtCompletion);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("runner")]
    [InlineData("cleanup")]
    public async Task FailureBeforeCommitPreservesSession(string failure)
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var original = File.ReadAllText(Path.Combine(_root.FullName, "sessions", session.Id + ".json"));
        using var cancellation = new CancellationTokenSource();
        var runtime = Runtime(new Runner((_, _, context) =>
        {
            if (failure == "cancel")
            {
                context.CancellationToken.Register(() => cancellation.Cancel());
            }
            if (failure == "runner")
            {
                throw new InvalidOperationException("runner failed");
            }
            if (failure == "cleanup")
            {
                Directory.Move(_temporaryPath!, Path.Combine(_root.FullName, "owned"));
                Directory.CreateDirectory(_temporaryPath!);
            }
            return Task.FromResult(new AgentResult("answer", []));
        }), store, ProbeRegistry());
        await Assert.ThrowsAnyAsync<Exception>(() =>
            runtime.ChatInContextAsync(new AuximChatRequest("prompt"), cancellationToken: cancellation.Token));
        Assert.Equal(original, File.ReadAllText(Path.Combine(_root.FullName, "sessions", session.Id + ".json")));
    }

    [Fact]
    public async Task LegacyCancellationBeforeCommitLeavesTheSessionEmpty()
    {
        var store = new SessionStore(_root.FullName);
        using var cancellation = new CancellationTokenSource();
        var runtime = Runtime(new Runner((_, _, _) => throw new InvalidOperationException(),
            () => cancellation.Cancel()), store);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.ChatAsync(new AuximChatRequest("prompt"), cancellationToken: cancellation.Token));
        Assert.Empty(store.GetOrCreateCurrent().Messages);
    }

    [Fact]
    public async Task ExplicitAndNewSessionSelectionPreservePointerSemantics()
    {
        var store = new SessionStore(_root.FullName);
        var current = store.NewSession("current");
        var explicitSession = store.NewSession("explicit", makeCurrent: false);
        var runtime = Runtime(new Runner((_, _, _) => Task.FromResult(new AgentResult("answer", []))), store);
        var result = await runtime.ChatInContextAsync(new AuximChatRequest("prompt", SessionId: explicitSession.Id));
        Assert.Equal(explicitSession.Id, result.SessionId);
        Assert.Equal(current.Id, store.GetCurrentSessionId());
        Assert.Empty(store.TryLoad(current.Id)!.Messages);
        var next = await runtime.ChatInContextAsync(new AuximChatRequest("new", UseCurrentSession: false, AppendToSession: false));
        Assert.NotEqual(current.Id, next.SessionId);
        Assert.Equal(next.SessionId, store.GetCurrentSessionId());
        Assert.Empty(store.TryLoad(next.SessionId)!.Messages);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ChatInContextAsync(new AuximChatRequest("missing", SessionId: "absent")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFailureReportsOneFailureAndLeavesThePriorFileIntact(bool legacy)
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var path = Path.Combine(_root.FullName, "sessions", session.Id + ".json");
        var saved = Path.Combine(_root.FullName, "saved.json");
        var events = new List<RuntimeEvent>();
        var options = new AuximRuntimeOptions
        {
            EventSink = new DelegateRuntimeEventSink((value, _) =>
            {
                events.Add(value);
                if (value is RuntimeRunStartedEvent)
                {
                    File.Move(path, saved);
                    Directory.CreateDirectory(path);
                }
                return ValueTask.CompletedTask;
            }),
        };
        var original = File.ReadAllText(path);
        var runtime = Runtime(new Runner((_, _, _) => Task.FromResult(new AgentResult("answer", []))), store);
        var exception = await Record.ExceptionAsync(() => legacy
            ? runtime.ChatAsync(new AuximChatRequest("prompt"), options)
            : runtime.ChatInContextAsync(new AuximChatRequest("prompt"), options));
        Assert.True(exception is IOException or UnauthorizedAccessException, $"Unexpected exception: {exception}");
        Assert.Equal(original, File.ReadAllText(saved));
        Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Single(events.OfType<RuntimeRunFailedEvent>());
    }

    private string? _temporaryPath;

    private ToolRegistry ProbeRegistry()
    {
        var registry = new ToolRegistry();
        var definition = new ToolDefinition("probe", "test", "", (_, _) => Task.FromResult(""));
        registry.Register(definition with { ResourceViewBinder = view =>
        {
            _temporaryPath = view.ResolveToHostPath("/tmp");
            return definition;
        } });
        return registry;
    }

    [Fact]
    public async Task OutstandingToolIsDrainedBeforeFailureAndDoesNotCommit()
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new ToolRegistry();
        string? tmp = null;
        Task<string>? operation = null;
        var tool = new ToolDefinition("hold", "test", "", async (_, token) =>
        {
            using var registration = token.Register(() => stopping.TrySetResult());
            await release.Task;
            token.ThrowIfCancellationRequested();
            return "done";
        });
        registry.Register(tool with { ResourceViewBinder = view =>
        {
            tmp = view.ResolveToHostPath("/tmp");
            return tool;
        } });
        var events = new List<RuntimeEvent>();
        var runtime = Runtime(new Runner((_, _, context) =>
        {
            operation = context.InvokeToolAsync("hold", new Dictionary<string, object?>());
            return Task.FromResult(new AgentResult("answer", []));
        }), store, registry);
        var run = runtime.ChatInContextAsync(new AuximChatRequest("prompt"), new AuximRuntimeOptions
        {
            EventSink = new DelegateRuntimeEventSink((value, _) =>
            {
                events.Add(value);
                return ValueTask.CompletedTask;
            }),
        });
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Directory.Exists(tmp));
            Assert.False(run.IsCompleted);
            Assert.Empty(store.TryLoad(session.Id)!.Messages);
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.False(Directory.Exists(tmp));
        Assert.Empty(store.TryLoad(session.Id)!.Messages);
        Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
        Assert.Single(events.OfType<RuntimeRunFailedEvent>());
    }

    [Fact]
    public void NewSessionFileIsOwnerOnlyOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var path = Path.Combine(_root.FullName, "sessions", session.Id + ".json");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    public void AtomicSessionReplacementPreservesUnixMode(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var path = Path.Combine(_root.FullName, "sessions", session.Id + ".json");
        File.SetUnixFileMode(path, mode);
        store.AppendTurn(session, "prompt", "answer");
        Assert.Equal(mode, File.GetUnixFileMode(path));
        Assert.Equal(2, store.TryLoad(session.Id)!.Messages.Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void CancellationBeforeAtomicReplacementPreservesTheFileAndInMemoryTurn()
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var path = Path.Combine(_root.FullName, "sessions", session.Id + ".json");
        var original = File.ReadAllText(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => store.AppendTurn(session, "pending", "answer", cancellation.Token));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Empty(session.Messages);
        Assert.Equal("Untitled session", session.Title);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void FailedAtomicReplacementPreservesOriginalAndCleansStagingFile()
    {
        var store = new SessionStore(_root.FullName);
        var session = store.NewSession();
        var path = Path.Combine(_root.FullName, "sessions", session.Id + ".json");
        var original = File.ReadAllText(path);
        session.Messages.Add(new AgentMessage("user", "pending"));
        session.Id = "blocked";
        Directory.CreateDirectory(Path.Combine(_root.FullName, "sessions", "blocked.json"));
        var exception = Record.Exception(() => store.Save(session));
        Assert.True(exception is IOException or UnauthorizedAccessException, $"Unexpected exception: {exception}");
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    private AuximRuntimeService Runtime(IAgentRunner runner, SessionStore store, ToolRegistry? registry = null) =>
        new(runner, new RuntimeToolService(() => registry ?? BuiltInTools.CreateDefaultRegistry()), () => store,
            () => new AuximConfig { Sandbox = new SandboxConfig { Workspace = _root.FullName } },
            () => _root.FullName, () => "test");

    public void Dispose()
    {
        if (_temporaryPath is not null && Directory.Exists(_temporaryPath))
        {
            Directory.Delete(_temporaryPath, true);
        }
        _root.Delete(true);
    }

    private sealed class Runner(
        Func<string, IReadOnlyList<AgentMessage>, AuximExecutionContext, Task<AgentResult>> run,
        Action? legacyRun = null) : IAgentRunner
    {
        public Task<AgentResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            legacyRun?.Invoke();
            return Task.FromResult(new AgentResult("answer", []));
        }
        public Task<AgentResult> RunInContextAsync(string input, IReadOnlyList<AgentMessage> history, AuximExecutionContext context) =>
            run(input, history, context);
    }

    private sealed class UnsupportedRunner(bool contextOnly) : IAgentRunner
    {
        public Task<AgentResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy fallback must not run.");
        public Task<AgentResult> RunInContextAsync(string input, AuximExecutionContext context) =>
            throw new InvalidOperationException(contextOnly ? "History must not be dropped." : "Runner must not run.");
    }
}
