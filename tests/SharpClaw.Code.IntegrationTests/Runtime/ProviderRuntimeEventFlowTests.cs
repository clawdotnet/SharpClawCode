using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Events;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Providers.Abstractions;
using SharpClaw.Code.Providers.Configuration;
using SharpClaw.Code.Providers.Models;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Runtime.Abstractions;
using SharpClaw.Code.Sessions.Abstractions;
using SharpClaw.Code.Telemetry.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>
/// Verifies provider activity is surfaced through the runtime flow.
/// </summary>
public sealed class ProviderRuntimeEventFlowTests
{
    private static readonly DateTimeOffset BaseTimestampUtc = new(2026, 4, 6, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Ensures streamed provider activity becomes part of the durable runtime event sequence.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_include_provider_runtime_events_when_provider_streams()
    {
        var workspacePath = CreateTemporaryWorkspace();
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
        services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
        services.AddSingleton<IModelProviderResolver, StubModelProviderResolver>();
        using var serviceProvider = services.BuildServiceProvider();

        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var result = await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "stream something useful",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        result.FinalOutput.Should().Be("Hello world");
        result.Events.Should().ContainSingle(runtimeEvent => runtimeEvent is ProviderStartedEvent);
        result.Events.OfType<ProviderDeltaEvent>().Select(providerDeltaEvent => providerDeltaEvent.Content).Should().ContainInOrder("Hello", " world");
        result.Events.OfType<ProviderCompletedEvent>().Should().ContainSingle(providerCompletedEvent => providerCompletedEvent.ProviderName == "stub-provider");
    }

    /// <summary>
    /// Ensures a missing provider fails the turn with a classified provider exception.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_fail_when_provider_is_missing()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, MissingProviderAuthFlowService>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var sessionStore = serviceProvider.GetRequiredService<ISessionStore>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "missing provider",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "missing-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.MissingProvider);

        var latestSession = await sessionStore.GetLatestAsync(workspacePath, CancellationToken.None);
        latestSession.Should().NotBeNull();
        latestSession!.State.Should().Be(SessionLifecycleState.Failed);
    }

    /// <summary>
    /// Ensures provider stream failures fail the turn with a classified provider exception.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_fail_when_provider_stream_fails()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, ThrowingModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var sessionStore = serviceProvider.GetRequiredService<ISessionStore>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "provider failure",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.StreamFailed);

        var latestSession = await sessionStore.GetLatestAsync(workspacePath, CancellationToken.None);
        latestSession.Should().NotBeNull();
        latestSession!.State.Should().Be(SessionLifecycleState.Failed);

        // The stream threw without a terminal event; the logged start still gets a "failed" completion.
        var events = await serviceProvider.GetRequiredService<IEventStore>().ReadAllAsync(workspacePath, latestSession.Id, CancellationToken.None);
        events.Should().ContainSingle(runtimeEvent => runtimeEvent is ProviderStartedEvent);
        events.OfType<ProviderCompletedEvent>().Should().ContainSingle(completed => completed.Kind == "failed");
    }

    /// <summary>
    /// Ensures already-expired provider auth fails before any stream is started.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_fail_when_provider_auth_expired_before_stream()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, ExpiredAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, FailIfInvokedModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var sessionStore = serviceProvider.GetRequiredService<ISessionStore>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "provider auth expired",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.AuthenticationUnavailable);
        exception.Which.Message.Should().Contain("expired");

        var latestSession = await sessionStore.GetLatestAsync(workspacePath, CancellationToken.None);
        latestSession.Should().NotBeNull();
        latestSession!.State.Should().Be(SessionLifecycleState.Failed);
    }

    /// <summary>
    /// Ensures auth expiration reported by a streamed failure event fails the turn instead of returning partial text.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_fail_when_provider_stream_reports_expired_auth()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, AuthFailedEventModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var sessionStore = serviceProvider.GetRequiredService<ISessionStore>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "provider auth expires mid-stream",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.AuthenticationUnavailable);
        exception.Which.Message.Should().Contain("401");

        var latestSession = await sessionStore.GetLatestAsync(workspacePath, CancellationToken.None);
        latestSession.Should().NotBeNull();
        latestSession!.State.Should().Be(SessionLifecycleState.Failed);

        // The request and the text streamed before the failure stay in the session log.
        var events = await serviceProvider.GetRequiredService<IEventStore>().ReadAllAsync(workspacePath, latestSession.Id, CancellationToken.None);
        events.Should().ContainSingle(runtimeEvent => runtimeEvent is ProviderStartedEvent);
        events.OfType<ProviderDeltaEvent>().Select(delta => delta.Content).Should().ContainSingle().Which.Should().Be("partial");
        events.OfType<ProviderCompletedEvent>().Should().ContainSingle(completed => completed.Kind == "failed");
    }

    /// <summary>
    /// Ensures a sink that never finishes cannot hold up a failed turn while its provider events are logged.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_save_the_provider_failure_when_a_sink_hangs_on_its_events()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, AuthFailedEventModelProviderResolver>();
            services.AddSingleton<IRuntimeEventSink, HangingProviderEventSink>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();
        var sessionStore = serviceProvider.GetRequiredService<ISessionStore>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "provider fails while a sink hangs",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.AuthenticationUnavailable);

        var latestSession = await sessionStore.GetLatestAsync(workspacePath, CancellationToken.None);
        latestSession!.State.Should().Be(SessionLifecycleState.Failed);
    }

    /// <summary>
    /// Ensures unauthenticated providers fail explicitly instead of returning placeholder content.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_fail_when_provider_is_not_authenticated()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, UnauthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, StubModelProviderResolver>();
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();

        var act = async () => await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "provider auth failure",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<ProviderExecutionException>();
        exception.Which.Kind.Should().Be(ProviderFailureKind.AuthenticationUnavailable);
    }

    /// <summary>
    /// Ensures a failed primary stream can be replaced by an authenticated fallback.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_use_fallback_provider_after_primary_stream_failure()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver, FallbackModelProviderResolver>();
            services.Configure<ProviderCatalogOptions>(options => options.FallbackModels["fallback-provider"] = "fallback-model");
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();

        var result = await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "use a fallback",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        result.FinalOutput.Should().Be("Hello world");
        result.Events.OfType<ProviderStartedEvent>().Should().ContainSingle(e => e.ProviderName == "fallback-provider");
    }

    /// <summary>
    /// Ensures a provider's fallback-model mapping cannot replace its explicitly requested primary model.
    /// </summary>
    [Fact]
    public async Task RunPrompt_should_preserve_requested_model_for_primary_provider()
    {
        var workspacePath = CreateTemporaryWorkspace();
        using var serviceProvider = CreateRuntimeServices(services =>
        {
            services.AddSingleton<IProviderRequestPreflight, PassthroughPreflight>();
            services.AddSingleton<IAuthFlowService, AlwaysAuthenticatedAuthFlowService>();
            services.AddSingleton<IModelProviderResolver>(new ExpectedModelProviderResolver("stub-model"));
            services.Configure<ProviderCatalogOptions>(options => options.FallbackModels["stub-provider"] = "fallback-model");
        });
        var runtime = serviceProvider.GetRequiredService<IConversationRuntime>();

        var result = await runtime.RunPromptAsync(
            new RunPromptRequest(
                Prompt: "preserve the primary model",
                SessionId: null,
                WorkingDirectory: workspacePath,
                PermissionMode: PermissionMode.WorkspaceWrite,
                OutputFormat: OutputFormat.Text,
                Metadata: new Dictionary<string, string>
                {
                    ["provider"] = "stub-provider",
                    ["model"] = "stub-model"
                }),
            CancellationToken.None);

        result.FinalOutput.Should().Be("Hello world");
    }

    private static string CreateTemporaryWorkspace()
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), "sharpclaw-provider-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspacePath);
        return workspacePath;
    }

    private static ServiceProvider CreateRuntimeServices(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        configure(services);
        return services.BuildServiceProvider();
    }

    private sealed class PassthroughPreflight : IProviderRequestPreflight
    {
        public ProviderRequest Prepare(ProviderRequest request) => request;
    }

    private sealed class AlwaysAuthenticatedAuthFlowService : IAuthFlowService
    {
        public Task<AuthStatus> GetStatusAsync(string providerName, CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", true, providerName, null, null, ["api"]));
    }

    private sealed class MissingProviderAuthFlowService : IAuthFlowService
    {
        public Task<AuthStatus> GetStatusAsync(string providerName, CancellationToken cancellationToken)
            => throw new InvalidOperationException($"Provider '{providerName}' is not registered.");
    }

    private sealed class UnauthenticatedAuthFlowService : IAuthFlowService
    {
        public Task<AuthStatus> GetStatusAsync(string providerName, CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", false, providerName, null, null, ["api"]));
    }

    private sealed class ExpiredAuthFlowService : IAuthFlowService
    {
        public Task<AuthStatus> GetStatusAsync(string providerName, CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus(
                "stub-subject",
                true,
                providerName,
                null,
                DateTimeOffset.UtcNow.AddMinutes(-1),
                ["api"]));
    }

    private sealed class StubModelProviderResolver : IModelProviderResolver
    {
        public IModelProvider Resolve(string providerName) => new StubModelProvider();
    }

    private sealed class ThrowingModelProviderResolver : IModelProviderResolver
    {
        public IModelProvider Resolve(string providerName) => new ThrowingModelProvider();
    }

    private sealed class FallbackModelProviderResolver : IModelProviderResolver
    {
        private readonly IModelProvider _primary = new ThrowingModelProvider();
        private readonly IModelProvider _fallback = new StubModelProvider("fallback-provider", "fallback-model");

        public IModelProvider Resolve(string providerName) => _primary;

        public IReadOnlyList<IModelProvider> ResolveCandidates(string providerName) => [_primary, _fallback];
    }

    private sealed class ExpectedModelProviderResolver(string expectedModel) : IModelProviderResolver
    {
        private readonly IModelProvider _provider = new StubModelProvider(expectedModel: expectedModel);

        public IModelProvider Resolve(string providerName) => _provider;
    }

    private sealed class FailIfInvokedModelProviderResolver : IModelProviderResolver
    {
        public IModelProvider Resolve(string providerName) => new FailIfInvokedModelProvider();
    }

    private sealed class AuthFailedEventModelProviderResolver : IModelProviderResolver
    {
        public IModelProvider Resolve(string providerName) => new AuthFailedEventModelProvider();
    }

    private sealed class StubModelProvider(string providerName = "stub-provider", string? expectedModel = null) : IModelProvider
    {
        public string ProviderName => providerName;

        public Task<AuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", true, ProviderName, null, null, ["api"]));

        public Task<ProviderStreamHandle> StartStreamAsync(ProviderRequest request, CancellationToken cancellationToken)
            => expectedModel is not null && !string.Equals(request.Model, expectedModel, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"Expected model '{expectedModel}', received '{request.Model}'.")
                : Task.FromResult(new ProviderStreamHandle(request, StreamEventsAsync(request)));

        private static async IAsyncEnumerable<ProviderEvent> StreamEventsAsync(ProviderRequest request)
        {
            yield return new ProviderEvent("provider-event-1", request.Id, "delta", BaseTimestampUtc.AddMilliseconds(1), "Hello", false, null);
            await Task.Yield();
            yield return new ProviderEvent("provider-event-2", request.Id, "delta", BaseTimestampUtc.AddMilliseconds(2), " world", false, null);
            await Task.Yield();
            yield return new ProviderEvent("provider-event-3", request.Id, "completed", BaseTimestampUtc.AddMilliseconds(3), null, true, new UsageSnapshot(1, 2, 0, 3, null));
        }
    }

    private sealed class ThrowingModelProvider : IModelProvider
    {
        public string ProviderName => "stub-provider";

        public Task<AuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", true, ProviderName, null, null, ["api"]));

        public Task<ProviderStreamHandle> StartStreamAsync(ProviderRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new ProviderStreamHandle(request, ThrowAsync()));

        private static async IAsyncEnumerable<ProviderEvent> ThrowAsync()
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class FailIfInvokedModelProvider : IModelProvider
    {
        public string ProviderName => "stub-provider";

        public Task<AuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", true, ProviderName, null, null, ["api"]));

        public Task<ProviderStreamHandle> StartStreamAsync(ProviderRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The provider stream should not start when auth is expired.");
    }

    private sealed class HangingProviderEventSink : IRuntimeEventSink
    {
        public Task PublishAsync(RuntimeEventEnvelope envelope, CancellationToken cancellationToken)
            => envelope.Event is ProviderStartedEvent ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
    }

    private sealed class AuthFailedEventModelProvider : IModelProvider
    {
        public string ProviderName => "stub-provider";

        public Task<AuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new AuthStatus("stub-subject", true, ProviderName, null, null, ["api"]));

        public Task<ProviderStreamHandle> StartStreamAsync(ProviderRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new ProviderStreamHandle(request, StreamEventsAsync(request)));

        private static async IAsyncEnumerable<ProviderEvent> StreamEventsAsync(ProviderRequest request)
        {
            yield return new ProviderEvent("provider-event-auth-1", request.Id, "delta", BaseTimestampUtc.AddMilliseconds(1), "partial", false, null);
            await Task.Yield();
            yield return new ProviderEvent(
                "provider-event-auth-2",
                request.Id,
                "failed",
                BaseTimestampUtc.AddMilliseconds(2),
                "HTTP 401 Unauthorized: token expired during streamed response.",
                true,
                null);
        }
    }
}
