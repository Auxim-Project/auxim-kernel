using System.Collections.Concurrent;
using Auxim.Core.Approval;
using Auxim.Core.Config;
using Auxim.Core.Resources;
using Auxim.Core.Runtime;
using Auxim.Core.Tools;
using Auxim.Tools;
using Xunit;

namespace Auxim.Core.Tests;

public sealed class GeneralExecutionTests : IDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("auxim-general-execution-tests-");

    [Fact]
    public async Task ReturnsTypedHostValueAndActualIdentityWithoutRunnerOrSession()
    {
        var events = new ConcurrentQueue<RuntimeEvent>();
        var value = new HostValue(42, () => "not serializable");
        AuximExecutionContext? captured = null;
        var result = await Runtime().ExecuteInContextAsync(context =>
        {
            captured = context;
            Assert.Empty(context.SessionId);
            return Task.FromResult(value);
        }, Observe(events));

        Assert.Equal(AuximExecutionOutcome.Succeeded, result.Outcome);
        Assert.Same(value, result.Value);
        Assert.Null(result.Error);
        Assert.NotNull(captured);
        Assert.Equal(captured.ExecutionId, result.ExecutionId);
        Assert.Equal(captured.RunId, result.RunId);
        Assert.NotEqual(Guid.Empty, captured.ExecutionId.Value);
        Assert.Throws<ObjectDisposedException>(() => captured.ListTools());
        AssertEvents(result, events, "run.started", "run.completed");
        var terminal = Assert.IsType<RuntimeRunCompletedEvent>(events.Last());
        Assert.Empty(terminal.FinalResponse);
        Assert.Empty(terminal.SessionId);
    }

    [Fact]
    public async Task UsesBoundToolAllowlistResourcePermissionsAndApproval()
    {
        var registry = new ToolRegistry();
        FileTools.Register(registry);
        var events = new ConcurrentQueue<RuntimeEvent>();
        var result = await Runtime(registry).ExecuteInContextAsync(async context =>
        {
            Assert.Equal("file.write", Assert.Single(context.ListTools()).Name);
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.InvokeToolAsync("file.read", Args("allowed.txt")));
            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(
                () => context.InvokeToolAsync("file.write", Args("blocked.txt")));
            return await context.InvokeToolAsync("file.write", Args("allowed.txt"));
        }, new AuximRuntimeOptions
        {
            AllowedToolNames = ["file.write"],
            ResourcePermissions = [new VafsResourcePermission(ResourceAction.Write, "/workspace/allowed.txt")],
            EventSink = Observe(events).EventSink,
        });

        Assert.Equal(AuximExecutionOutcome.Failed, result.Outcome);
        Assert.IsType<ToolApprovalDeniedException>(result.Error);
        Assert.Empty(Directory.GetFiles(_root.FullName));
        var approval = Assert.Single(events.OfType<RuntimeApprovalRequestedEvent>());
        Assert.Equal("file.write", approval.Request.ToolName);
        Assert.All(events.OfType<RuntimeToolCompletedEvent>(), value => Assert.Equal("denied", value.Outcome));
        Assert.Equal(3, events.OfType<RuntimeToolCompletedEvent>().Count());
        Assert.All(events, value =>
        {
            Assert.Equal(result.ExecutionId, value.ExecutionId);
            Assert.Equal(result.RunId, value.RunId);
        });
        Assert.False(Assert.IsType<RuntimeRunFailedEvent>(events.Last()).IsCanceled);
        Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalSinkFailureAndLateCancellationPreserveOutcome(bool fail)
    {
        var events = new ConcurrentQueue<RuntimeEvent>();
        using var cancellation = new CancellationTokenSource();
        var error = new OperationCanceledException("Unrelated cancellation.");
        var result = await Runtime().ExecuteInContextAsync<int?>(_ =>
            fail ? throw error : Task.FromResult<int?>(null),
            Observe(events, value =>
            {
                if (value is RuntimeRunFailedEvent or RuntimeRunCompletedEvent)
                {
                    cancellation.Cancel();
                    throw new InvalidOperationException("Terminal delivery failed.");
                }
            }), cancellation.Token);

        Assert.Equal(fail ? AuximExecutionOutcome.Failed : AuximExecutionOutcome.Succeeded, result.Outcome);
        Assert.Same(fail ? error : null, result.Error);
        Assert.Null(result.Value);
        AssertEvents(result, events, "run.started", fail ? "run.failed" : "run.completed");
        if (fail)
        {
            Assert.False(Assert.IsType<RuntimeRunFailedEvent>(events.Last()).IsCanceled);
        }
    }

    [Theory]
    [InlineData("cleanup")]
    [InlineData("cancellation")]
    [InlineData("cooperative cancellation")]
    [InlineData("operation error")]
    public async Task PreservesPrimaryOutcomeWhenCleanupFails(string scenario)
    {
        string? tmp = null;
        var registry = ProbeRegistry(path => tmp = path);
        var moved = Path.Combine(_root.FullName, "owned-tmp");
        var events = new ConcurrentQueue<RuntimeEvent>();
        using var cancellation = new CancellationTokenSource();
        var error = new InvalidOperationException("Host operation failed.");
        try
        {
            var result = await Runtime(registry).ExecuteInContextAsync(context =>
            {
                Directory.Move(tmp!, moved);
                Directory.CreateDirectory(tmp!);
                if (scenario != "cleanup")
                {
                    cancellation.Cancel();
                }
                if (scenario == "operation error")
                {
                    throw error;
                }
                if (scenario == "cooperative cancellation")
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                }

                return Task.FromResult(42);
            }, Observe(events), cancellation.Token);

            var canceled = scenario is "cancellation" or "cooperative cancellation";
            Assert.Equal(canceled ? AuximExecutionOutcome.Canceled : AuximExecutionOutcome.Failed, result.Outcome);
            AssertEvents(result, events, "run.started", "run.failed");
            Assert.Equal(canceled, Assert.IsType<RuntimeRunFailedEvent>(events.Last()).IsCanceled);
            if (canceled)
            {
                Assert.IsAssignableFrom<OperationCanceledException>(result.Error);
            }
            else if (scenario == "operation error")
            {
                Assert.Same(error, result.Error);
            }
            else
            {
                Assert.Contains("cleanup failed", Assert.IsType<IOException>(result.Error).Message);
            }

            Assert.True(Directory.Exists(tmp));
            Assert.Contains("Cleanup failed", File.ReadAllText(Path.Combine(_root.FullName, "logs", "agent.log")));
        }
        finally
        {
            if (tmp is not null && Directory.Exists(tmp))
            {
                Directory.Delete(tmp);
            }
        }
    }

    [Fact]
    public async Task CancelsAndDrainsOutstandingToolBeforeCleanupAndFailureEvent()
    {
        string? tmp = null;
        var registry = ProbeRegistry(path => tmp = path);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new ToolDefinition("test.hold", "test", "", async (_, token) =>
        {
            using var registration = token.Register(() => stopping.TrySetResult());
            await release.Task.WaitAsync(WaitLimit);
            token.ThrowIfCancellationRequested();
            return "";
        });
        registry.Register(tool with { ResourceViewBinder = _ => tool });
        Task<string>? pending = null;
        bool? directoryExistsAtTerminal = null;
        var events = new ConcurrentQueue<RuntimeEvent>();
        var run = Runtime(registry).ExecuteInContextAsync(context =>
        {
            pending = context.InvokeToolAsync("test.hold", new Dictionary<string, object?>());
            return Task.FromResult(42);
        }, Observe(events, value =>
        {
            if (value is RuntimeRunFailedEvent)
            {
                directoryExistsAtTerminal = Directory.Exists(tmp);
            }
        }));
        try
        {
            await stopping.Task.WaitAsync(WaitLimit);
            Assert.True(Directory.Exists(tmp));
            Assert.False(run.IsCompleted);
            Assert.DoesNotContain(events, value => value is RuntimeRunFailedEvent or RuntimeRunCompletedEvent);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending!.WaitAsync(WaitLimit));
        var result = await run.WaitAsync(WaitLimit);
        Assert.Equal(AuximExecutionOutcome.Failed, result.Outcome);
        Assert.Contains("outstanding context operation", Assert.IsType<InvalidOperationException>(result.Error).Message);
        Assert.Equal(false, directoryExistsAtTerminal);
        Assert.Equal(result.ExecutionId, Assert.Single(events.OfType<RuntimeRunFailedEvent>()).ExecutionId);
        Assert.Empty(events.OfType<RuntimeRunCompletedEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsMissingIdentityWhenContextCreationDoesNotFinish(bool preCanceled)
    {
        using var cancellation = new CancellationTokenSource();
        if (preCanceled)
        {
            cancellation.Cancel();
        }

        string? tmp = null;
        var error = new InvalidOperationException("Binding failed.");
        var registry = ProbeRegistry(path =>
        {
            tmp = path;
            throw error;
        });
        var events = new ConcurrentQueue<RuntimeEvent>();
        var invoked = false;
        var result = await Runtime(registry).ExecuteInContextAsync(_ =>
        {
            invoked = true;
            return Task.FromResult(42);
        }, Observe(events), cancellation.Token);

        Assert.False(invoked);
        Assert.Null(result.ExecutionId);
        Assert.Null(result.RunId);
        Assert.Empty(events);
        if (preCanceled)
        {
            Assert.Equal(AuximExecutionOutcome.Canceled, result.Outcome);
            Assert.IsAssignableFrom<OperationCanceledException>(result.Error);
            Assert.Null(tmp);
        }
        else
        {
            Assert.Equal(AuximExecutionOutcome.Failed, result.Outcome);
            Assert.Same(error, result.Error);
            Assert.NotNull(tmp);
            Assert.False(Directory.Exists(tmp));
        }
    }

    [Fact]
    public async Task CancellationDuringBindingCleansUpWithoutAnOrphanTerminalEvent()
    {
        string? tmp = null;
        using var cancellation = new CancellationTokenSource();
        var registry = ProbeRegistry(path =>
        {
            tmp = path;
            cancellation.Cancel();
        });
        var events = new ConcurrentQueue<RuntimeEvent>();
        var invoked = false;
        var result = await Runtime(registry).ExecuteInContextAsync(_ =>
        {
            invoked = true;
            return Task.FromResult(42);
        }, Observe(events), cancellation.Token);

        Assert.False(invoked);
        Assert.NotNull(result.ExecutionId);
        Assert.NotNull(result.RunId);
        Assert.Equal(AuximExecutionOutcome.Canceled, result.Outcome);
        Assert.IsAssignableFrom<OperationCanceledException>(result.Error);
        Assert.Empty(events);
        Assert.NotNull(tmp);
        Assert.False(Directory.Exists(tmp));
    }

    private AuximRuntimeService Runtime(ToolRegistry? registry = null) => new(
        tools: registry is null ? null : new RuntimeToolService(() => registry),
        sessionStoreFactory: () => throw new InvalidOperationException("Host operations do not use sessions."),
        configLoader: () => new AuximConfig { Sandbox = new SandboxConfig { Workspace = _root.FullName } },
        homeDirectory: () => _root.FullName);

    private static ToolRegistry ProbeRegistry(Action<string> capture)
    {
        var registry = new ToolRegistry();
        var tool = new ToolDefinition("test.probe", "test", "", (_, _) => Task.FromResult(""));
        registry.Register(tool with { ResourceViewBinder = view =>
        {
            capture(view.ResolveToHostPath("/tmp"));
            return tool;
        } });
        return registry;
    }

    private static Dictionary<string, object?> Args(string fileName) => new()
    {
        ["path"] = $"/workspace/{fileName}",
        ["content"] = "test",
    };

    private static AuximRuntimeOptions Observe(ConcurrentQueue<RuntimeEvent> events, Action<RuntimeEvent>? observe = null) =>
        new()
        {
            EventSink = new DelegateRuntimeEventSink((value, _) =>
            {
                events.Enqueue(value);
                observe?.Invoke(value);
                return ValueTask.CompletedTask;
            }),
        };

    private static void AssertEvents<T>(
        AuximExecutionResult<T> result, ConcurrentQueue<RuntimeEvent> events, params string[] kinds)
    {
        Assert.Equal(kinds, events.Select(value => value.Kind));
        Assert.All(events, value =>
        {
            Assert.Equal(result.ExecutionId, value.ExecutionId);
            Assert.Equal(result.RunId, value.RunId);
        });
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed record HostValue(int Number, Func<string> Callback);
}
