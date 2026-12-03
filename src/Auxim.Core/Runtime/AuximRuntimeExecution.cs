using System.Collections.Frozen;
using System.Runtime.ExceptionServices;
using Auxim.Core.Approval;
using Auxim.Core.Config;
using Auxim.Core.Logging;
using Auxim.Core.Resources;
using Auxim.Core.State;
using Auxim.Core.Tools;
using Auxim.VAFS;

namespace Auxim.Core.Runtime;

public sealed partial class AuximRuntimeService
{
    private readonly object _executionOwner = new();

    /// <summary>
    /// Runs a trusted in-process host operation in a fresh, sessionless Kernel context.
    /// The result includes the final outcome after admitted work has drained and cleanup has finished.
    /// </summary>
    public async Task<AuximExecutionResult<T>> ExecuteInContextAsync<T>(
        Func<AuximExecutionContext, Task<T>> operation,
        AuximRuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        try
        {
            return await RunRootInContextAsync(operation, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return new AuximExecutionResult<T>(null, GetFailureOutcome(exception, cancellationToken), default, exception);
        }
    }

    /// <summary>
    /// Runs an opted-in, trusted in-process runner in a Kernel-owned scope without a session.
    /// The scope is closed and outstanding bound operations are canceled and drained before this call returns.
    /// </summary>
    /// <exception cref="NotSupportedException">
    /// The runner has not opted in, or the configured tool service cannot supply a bound catalog.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The runner returned normally with outstanding context operations.
    /// </exception>
    public Task<AgentResult> RunInContextAsync(
        string userInput,
        AuximRuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
        => RunContextTurnAsync(userInput, options, cancellationToken);

    /// <summary>
    /// Runs a session turn with detached structured history and fresh context-bound capabilities.
    /// The context is closed before committing the turn. Terminal delivery cannot undo a successful commit.
    /// </summary>
    public async Task<AuximChatResult> ChatInContextAsync(
        AuximChatRequest request,
        AuximRuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        cancellationToken.ThrowIfCancellationRequested();
        RequireAgentRunner();
        var sessions = _sessionStoreFactory();
        var session = ResolveSession(sessions, request);
        var history = Array.AsReadOnly(session.Messages.Select(message => message with
        {
            ToolCalls = message.ToolCalls is null ? null : Array.AsReadOnly(message.ToolCalls.ToArray()),
        }).ToArray());
        AuximRunId runId = default;
        var result = await RunContextTurnAsync(request.Prompt, options, cancellationToken,
            session.Id, history, (context, turn) =>
            {
                runId = context.RunId;
                if (request.AppendToSession)
                {
                    sessions.AppendTurn(session, request.Prompt, turn.FinalResponse, cancellationToken);
                }
            }).ConfigureAwait(false);
        return new AuximChatResult(result.FinalResponse, result.Messages, session.Id, runId);
    }

    private async Task<AgentResult> RunContextTurnAsync(
        string userInput, AuximRuntimeOptions? options, CancellationToken cancellationToken,
        string sessionId = "", IReadOnlyList<AgentMessage>? history = null,
        Action<AuximExecutionContext, AgentResult>? commit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userInput);
        cancellationToken.ThrowIfCancellationRequested();
        var runner = RequireAgentRunner();
        var result = await RunRootInContextAsync(
            context => history is null
                ? runner.RunInContextAsync(userInput, context)
                : runner.RunInContextAsync(userInput, history, context),
            options, cancellationToken, sessionId, commit, static turn => turn.FinalResponse).ConfigureAwait(false);
        return Unwrap(result);
    }

    private async Task<AuximExecutionResult<T>> RunRootInContextAsync<T>(
        Func<AuximExecutionContext, Task<T>> operation, AuximRuntimeOptions? options, CancellationToken cancellationToken,
        string sessionId = "", Action<AuximExecutionContext, T>? commit = null, Func<T, string>? finalResponse = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var allowedToolNames = CaptureAllowedToolNames(options);
        var resourcePermissions = CaptureResourcePermissions(options);
        var configuration = _configLoader().Snapshot();
        var registry = _tools switch
        {
            RuntimeToolService service => service.CreateRegistry(),
            EmptyRuntimeToolService => new ToolRegistry(),
            _ => throw new NotSupportedException(
                "Context-bound execution requires a RuntimeToolService with a capturable tool catalog."),
        };
        var toolBindings = registry.ListRegistrations()
            .Where(registration => registration.Definition.ResourceViewBinder is not null
                && (allowedToolNames is null || allowedToolNames.Contains(registration.Definition.Name)))
            .Select(registration => (registration.Definition.Name, registration.Definition.ResourceViewBinder!,
                registration.SupportsResourceRebinding));
        var homeDirectory = _homeDirectory();
        var eventSink = CreateEventSink(homeDirectory, options?.EventSink);
        var resources = new ExecutionResourceView(configuration.Sandbox, homeDirectory,
            followDirectoryLinksInListings: resourcePermissions is null);
        return await RunWithResourceViewAsync(operation, configuration, resources, toolBindings, resourcePermissions,
            homeDirectory, options?.ApprovalHandler ?? NonInteractiveApprovalHandler.Instance, eventSink, cancellationToken,
            sessionId: sessionId, commit: commit, finalResponse: finalResponse)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a child of an active context owned by this service. The runner must support overlapping context runs.
    /// Null permission lists inherit the delegable subset and empty lists deny all in their respective category.
    /// The child inherits approval and event routing from the parent. Its private temporary mount receives no grants.
    /// </summary>
    public async Task<AgentResult> RunChildInContextAsync(
        AuximExecutionContext parent,
        string userInput,
        AuximRuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(userInput);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(parent.Owner, _executionOwner))
        {
            throw new ArgumentException("The parent context belongs to a different runtime service.", nameof(parent));
        }

        if (options?.ApprovalHandler is not null || options?.EventSink is not null)
        {
            throw new ArgumentException("Child executions inherit the parent's approval handler and event sink.", nameof(options));
        }

        var runner = RequireAgentRunner();
        if (!runner.SupportsConcurrentContextExecutions)
        {
            throw new NotSupportedException("The runner does not support overlapping context executions.");
        }

        parent.BeginOperation();
        var checkingPermissions = true;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(parent.CancellationToken, cancellationToken);
            var toolBindings = GetChildToolBindings(parent, CaptureAllowedToolNames(options));
            var resourcePermissions = VafsResourcePermissionPolicy.DeriveChildPermissions(
                parent.ResourceDomain, parent.ResourcePermissions, CaptureResourcePermissions(options));
            checkingPermissions = false;
            var parentResourcePolicy = parent.GetDelegationResourcePolicy();
            var configuration = parent.Configuration;
            parent.CancellationToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            var resources = new ExecutionResourceView(parent.ResourceDomain, parent.HomeDirectory);
            var result = await RunWithResourceViewAsync(context => runner.RunInContextAsync(userInput, context),
                configuration, resources, toolBindings, resourcePermissions,
                parent.HomeDirectory, parent.ApprovalHandler, parent.UnscopedEventSink, cancellation.Token,
                parentResourcePolicy, parent.ExecutionId, finalResponse: static turn => turn.FinalResponse)
                .ConfigureAwait(false);
            return Unwrap(result);
        }
        catch (UnauthorizedAccessException exception) when (checkingPermissions)
        {
            AuximLog.Warning(
                $"Child execution denied for execution {parent.ExecutionId}, run {parent.RunId}: {exception.Message}",
                parent.HomeDirectory);
            throw;
        }
        finally
        {
            parent.EndOperation();
        }
    }

    private static (string Name, Func<VirtualAgentFileSystem, ToolDefinition> Bind, bool CanRebind)[] GetChildToolBindings(
        AuximExecutionContext parent, IReadOnlySet<string>? requested)
    {
        if (requested is not null)
        {
            foreach (var name in requested)
            {
                if (!parent.ToolRebinders.TryGetValue(name, out var bind) || bind is null)
                {
                    throw new UnauthorizedAccessException($"The parent cannot delegate tool '{name}'.");
                }
            }
        }

        return parent.ToolRebinders
            .Where(tool => tool.Value is not null && (requested is null || requested.Contains(tool.Key)))
            .Select(tool => (tool.Key, tool.Value!, true))
            .ToArray();
    }

    private static IReadOnlySet<string>? CaptureAllowedToolNames(AuximRuntimeOptions? options) =>
        options?.AllowedToolNames?.Select(name =>
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException(
                    "AllowedToolNames cannot contain null, empty, or whitespace-only names.", nameof(options));
            }

            return name;
        }).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<VafsResourcePermission>? CaptureResourcePermissions(AuximRuntimeOptions? options) =>
        options?.ResourcePermissions is { } permissions ? Array.AsReadOnly(permissions.ToArray()) : null;

    private async Task<AuximExecutionResult<T>> RunWithResourceViewAsync<T>(
        Func<AuximExecutionContext, Task<T>> operation,
        AuximConfig configuration,
        ExecutionResourceView resources,
        IEnumerable<(string Name, Func<VirtualAgentFileSystem, ToolDefinition> Bind, bool CanRebind)> toolBindings,
        IReadOnlyList<VafsResourcePermission>? resourcePermissions,
        string homeDirectory,
        IApprovalHandler approvalHandler,
        IRuntimeEventSink eventSink,
        CancellationToken cancellationToken,
        VafsResourcePermissionPolicy? parentResourcePolicy = null,
        AuximExecutionId? parentExecutionId = null,
        string sessionId = "",
        Action<AuximExecutionContext, T>? commit = null,
        Func<T, string>? finalResponse = null)
    {
        AuximExecutionContext context;
        try
        {
            context = new AuximExecutionContext(
                _executionOwner, configuration, resources, toolBindings, resourcePermissions, homeDirectory,
                approvalHandler, eventSink, cancellationToken, parentResourcePolicy, parentExecutionId, sessionId);
        }
        catch
        {
            resources.DisposeAfterSetupFailure(homeDirectory);
            throw;
        }

        var startPublished = false;
        T result;
        string response;
        try
        {
            Exception? runFailure = null;
            int outstandingOperations;
            try
            {
                await context.EventSink.PublishAsync(
                    new RuntimeRunStartedEvent(
                        RuntimeEventFactory.NewEventId(), RuntimeEventFactory.Now(), context.RunId, sessionId),
                    context.CancellationToken);
                startPublished = true;
                context.CancellationToken.ThrowIfCancellationRequested();
                var task = operation(context);
                context.TrackOperationTask(task);
                result = await task;
            }
            catch (Exception exception)
            {
                runFailure = exception;
                throw;
            }
            finally
            {
                var drained = context.BeginClose(out outstandingOperations);
                try
                {
                    await context.CloseAsync(homeDirectory, drained);
                }
                catch (Exception exception)
                {
                    AuximLog.Warning(
                        $"Cleanup failed for execution {context.ExecutionId}: {exception.GetType().Name}: {exception.Message}",
                        homeDirectory);
                    if (runFailure is null && outstandingOperations == 0 && !cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (outstandingOperations != 0)
            {
                var subject = finalResponse is null ? "host operation" : "runner";
                throw new InvalidOperationException(
                    $"The {subject} returned with {outstandingOperations} outstanding context operation(s).");
            }

            commit?.Invoke(context, result);
            response = finalResponse is null ? "" : finalResponse(result);
        }
        catch (Exception exception)
        {
            var outcome = GetFailureOutcome(exception, cancellationToken);
            if (startPublished || outcome != AuximExecutionOutcome.Canceled)
            {
                await context.EventSink.PublishAsync(
                    new RuntimeRunFailedEvent(
                        RuntimeEventFactory.NewEventId(), RuntimeEventFactory.Now(), context.RunId, sessionId, exception.Message)
                    {
                        IsCanceled = outcome == AuximExecutionOutcome.Canceled,
                    },
                    CancellationToken.None);
            }

            return new AuximExecutionResult<T>(context, outcome, default, exception);
        }

        await context.EventSink.PublishAsync(
            new RuntimeRunCompletedEvent(
                RuntimeEventFactory.NewEventId(), RuntimeEventFactory.Now(), context.RunId, sessionId, response),
            CancellationToken.None);
        return new AuximExecutionResult<T>(context, AuximExecutionOutcome.Succeeded, result, null);
    }

    private static AuximExecutionOutcome GetFailureOutcome(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? AuximExecutionOutcome.Canceled
            : AuximExecutionOutcome.Failed;

    private static T Unwrap<T>(AuximExecutionResult<T> result)
    {
        if (result.Error is { } error)
        {
            ExceptionDispatchInfo.Throw(error);
        }

        return result.Value!;
    }
}
