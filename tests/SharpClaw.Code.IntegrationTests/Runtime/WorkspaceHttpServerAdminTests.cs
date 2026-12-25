using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.IntegrationTests.Support;
using SharpClaw.Code.MockProvider;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Protocol.Serialization;
using SharpClaw.Code.Runtime;
using SharpClaw.Code.Runtime.Abstractions;

namespace SharpClaw.Code.IntegrationTests.Runtime;

/// <summary>
/// Verifies the embedded admin HTTP surface for provider, session, usage, package, and event inspection.
/// </summary>
public sealed class WorkspaceHttpServerAdminTests
{
    /// <summary>
    /// Ensures the admin server exposes provider catalog, session management, usage, package, and recent-event payloads.
    /// </summary>
    [Fact]
    public async Task Admin_endpoints_should_expose_provider_session_usage_package_and_event_data()
    {
        Environment.SetEnvironmentVariable("SHARPCLAW_SERVER_TOKEN", "integration-test-server-token-32-characters");
        var workspaceRoot = CreateTemporaryWorkspace();
        await File.WriteAllTextAsync(Path.Combine(workspaceRoot, "README.md"), "Workspace admin search content.");

        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        services.AddDeterministicMockModelProvider();
        using var serviceProvider = services.BuildServiceProvider();

        var server = serviceProvider.GetRequiredService<IWorkspaceHttpServer>();
        using var serverCts = new CancellationTokenSource();
        var (port, serverTask) = await StartServerAsync(server, workspaceRoot, serverCts.Token);

        try
        {
            using var httpClient = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(10),
            };
            httpClient.DefaultRequestHeaders.Add("X-SharpClaw-Server-Token", "integration-test-server-token-32-characters");

            using (var unauthenticated = new HttpClient { BaseAddress = httpClient.BaseAddress })
                (await unauthenticated.GetAsync("v1/status")).StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
            using (var browserRequest = new HttpRequestMessage(HttpMethod.Get, "v1/status"))
            {
                browserRequest.Headers.Add("Origin", "https://attacker.example");
                (await httpClient.SendAsync(browserRequest)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
            }
            // HttpListener can answer the next request on the same connections with an empty body after it rejects an
            // unknown Host, so this request gets its own client.
            using (var reboundClient = new HttpClient { BaseAddress = httpClient.BaseAddress })
            using (var rebound = new HttpRequestMessage(HttpMethod.Get, "v1/status"))
            {
                rebound.Headers.Host = "attacker.example";
                rebound.Headers.Add("X-SharpClaw-Server-Token", "integration-test-server-token-32-characters");
                ((int)(await reboundClient.SendAsync(rebound)).StatusCode).Should().BeGreaterThanOrEqualTo(400);
            }

            var providersJson = await httpClient.GetStringAsync("v1/admin/providers");
            providersJson.Should().Contain("mock");

            var authStatus = JsonSerializer.Deserialize(
                await httpClient.GetStringAsync("v1/admin/auth/status"),
                ProtocolJsonContext.Default.ApprovalAuthStatus);
            authStatus.Should().NotBeNull();

            using var createSessionResponse = await httpClient.PostAsync(
                "v1/admin/sessions",
                new StringContent("""{"permissionMode":"dangerFullAccess","outputFormat":"json"}""", Encoding.UTF8, "application/json"),
                CancellationToken.None);
            createSessionResponse.EnsureSuccessStatusCode();
            var createdSession = JsonSerializer.Deserialize(
                await createSessionResponse.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.ConversationSession);
            createdSession.Should().NotBeNull();
            createdSession!.PermissionMode.Should().Be(PermissionMode.WorkspaceWrite);

            using var forkSessionResponse = await httpClient.PostAsync(
                $"v1/admin/sessions/{createdSession!.Id}/fork",
                new StringContent(string.Empty, Encoding.UTF8, "application/json"),
                CancellationToken.None);
            forkSessionResponse.EnsureSuccessStatusCode();
            var forkedSession = JsonSerializer.Deserialize(
                await forkSessionResponse.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.ConversationSession);
            forkedSession.Should().NotBeNull();
            forkedSession!.Id.Should().NotBe(createdSession.Id);

            using var refreshResponse = await httpClient.PostAsync("v1/admin/index/refresh", new StringContent(string.Empty), CancellationToken.None);
            refreshResponse.EnsureSuccessStatusCode();
            var refresh = JsonSerializer.Deserialize(
                await refreshResponse.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.WorkspaceIndexRefreshResult);
            refresh.Should().NotBeNull();
            refresh!.IndexedFileCount.Should().BeGreaterThan(0);

            var installRequest = new ToolPackageInstallRequest(
                new ToolPackageManifest(
                    new ToolPackageReference("acme.echo", "1.0.0", "local", "echo-tool"),
                    "acme",
                    "Echo tools",
                    [new PackagedToolDescriptor("echo_tool", "Echoes content", """{"type":"object"}""")]),
                InstallSource: "unit-test",
                EnableAfterInstall: false);
            using var installResponse = await httpClient.PostAsync(
                "v1/admin/tool-packages/install",
                new StringContent(JsonSerializer.Serialize(installRequest, ProtocolJsonContext.Default.ToolPackageInstallRequest), Encoding.UTF8, "application/json"),
                CancellationToken.None);
            installResponse.EnsureSuccessStatusCode();
            var installed = JsonSerializer.Deserialize(
                await installResponse.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.InstalledToolPackage);
            installed.Should().NotBeNull();
            installed!.Manifest.Package.PackageId.Should().Be("acme.echo");

            var packageListJson = await httpClient.GetStringAsync("v1/admin/tool-packages");
            packageListJson.Should().Contain("acme.echo");

            using var promptResponse = await httpClient.PostAsync(
                "v1/prompt",
                new StringContent($$"""{"prompt":"run the admin server flow","model":"default","sessionId":"{{createdSession.Id}}"}""", Encoding.UTF8, "application/json"),
                CancellationToken.None);
            promptResponse.EnsureSuccessStatusCode();
            var promptResult = JsonSerializer.Deserialize(
                await promptResponse.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.TurnExecutionResult);
            promptResult.Should().NotBeNull();

            var usageSummary = JsonSerializer.Deserialize(
                await httpClient.GetStringAsync($"v1/admin/usage/summary?sessionId={Uri.EscapeDataString(createdSession.Id)}"),
                ProtocolJsonContext.Default.UsageMeteringSummaryReport);
            usageSummary.Should().NotBeNull();
            usageSummary!.ProviderRequestCount.Should().BeGreaterThan(0);
            usageSummary.TurnCount.Should().BeGreaterThan(0);

            var usageDetail = JsonSerializer.Deserialize(
                await httpClient.GetStringAsync($"v1/admin/usage/detail?sessionId={Uri.EscapeDataString(createdSession.Id)}&limit=10"),
                ProtocolJsonContext.Default.UsageMeteringDetailReport);
            usageDetail.Should().NotBeNull();
            usageDetail!.Records.Should().Contain(record => record.Kind == UsageMeteringRecordKind.ProviderUsage);
            usageDetail.Records.Should().Contain(record => record.Kind == UsageMeteringRecordKind.TurnExecution);

            var events = JsonSerializer.Deserialize(
                await httpClient.GetStringAsync("v1/admin/events/recent"),
                ProtocolJsonContext.Default.ListRuntimeEventEnvelope);
            events.Should().NotBeNull();
            events!.Should().Contain(envelope => envelope.EventType == nameof(SharpClaw.Code.Protocol.Events.TurnCompletedEvent));
        }
        finally
        {
            serverCts.Cancel();
            await serverTask;
        }
    }

    /// <summary>
    /// Ensures prompt JSON cannot raise the host's permission mode or leave a host-selected research mode.
    /// </summary>
    [Fact]
    public async Task Prompt_requests_cannot_raise_host_permission_or_primary_mode()
    {
        Environment.SetEnvironmentVariable("SHARPCLAW_SERVER_TOKEN", "integration-test-server-token-32-characters");
        var workspaceRoot = CreateTemporaryWorkspace();
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        services.AddDeterministicMockModelProvider();
        using var serviceProvider = services.BuildServiceProvider();
        var server = serviceProvider.GetRequiredService<IWorkspaceHttpServer>();
        using var serverCts = new CancellationTokenSource();
        var (port, serverTask) = await StartServerAsync(server, workspaceRoot, serverCts.Token, PermissionMode.ReadOnly, PrimaryMode.Research);

        try
        {
            using var httpClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(10) };
            httpClient.DefaultRequestHeaders.Add("X-SharpClaw-Server-Token", "integration-test-server-token-32-characters");

            using var promptResponse = await httpClient.PostAsync(
                "v1/prompt",
                new StringContent("""{"prompt":"escalate","model":"default","permissionMode":"dangerFullAccess","primaryMode":"build"}""", Encoding.UTF8, "application/json"),
                CancellationToken.None);
            promptResponse.EnsureSuccessStatusCode();
            var result = JsonSerializer.Deserialize(await promptResponse.Content.ReadAsStringAsync(), ProtocolJsonContext.Default.TurnExecutionResult)!;

            result.Session.PermissionMode.Should().Be(PermissionMode.ReadOnly);
            result.Session.Metadata![SharpClawWorkflowMetadataKeys.PrimaryMode].Should().BeEquivalentTo(nameof(PrimaryMode.Research));
        }
        finally
        {
            serverCts.Cancel();
            await serverTask;
        }
    }

    /// <summary>
    /// Ensures browsers on other origins, rebinding hosts, non-JSON bodies, and escalation attempts are rejected.
    /// </summary>
    [Fact]
    public async Task Server_should_reject_cross_origin_rebinding_and_permission_escalation()
    {
        Environment.SetEnvironmentVariable("SHARPCLAW_SERVER_TOKEN", "integration-test-server-token-32-characters");
        var workspaceRoot = CreateTemporaryWorkspace();
        var services = new ServiceCollection();
        services.AddSharpClawRuntime();
        services.AddDeterministicMockModelProvider();
        using var serviceProvider = services.BuildServiceProvider();

        var server = serviceProvider.GetRequiredService<IWorkspaceHttpServer>();
        using var serverCts = new CancellationTokenSource();
        var (port, serverTask) = await StartServerAsync(server, workspaceRoot, serverCts.Token);

        try
        {
            using var httpClient = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(10),
            };
            httpClient.DefaultRequestHeaders.Add("X-SharpClaw-Server-Token", "integration-test-server-token-32-characters");

            using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "v1/prompt")
            {
                Content = new StringContent("""{"prompt":"hi"}""", Encoding.UTF8, "application/json"),
            };
            crossOrigin.Headers.Add("Origin", "https://evil.example");
            using var crossOriginResponse = await httpClient.SendAsync(crossOrigin, CancellationToken.None);
            crossOriginResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);

            using var textPlain = await httpClient.PostAsync(
                "v1/prompt",
                new StringContent("""{"prompt":"hi"}""", Encoding.UTF8, "text/plain"),
                CancellationToken.None);
            textPlain.StatusCode.Should().Be(System.Net.HttpStatusCode.UnsupportedMediaType);

            using var malformed = await httpClient.PostAsync(
                "v1/admin/sessions",
                new StringContent("{not json", Encoding.UTF8, "application/json"),
                CancellationToken.None);
            malformed.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);

            using var escalation = await httpClient.PostAsync(
                "v1/admin/sessions",
                new StringContent("""{"permissionMode":"dangerFullAccess","outputFormat":"json"}""", Encoding.UTF8, "application/json"),
                CancellationToken.None);
            escalation.EnsureSuccessStatusCode();
            var session = JsonSerializer.Deserialize(
                await escalation.Content.ReadAsStringAsync(),
                ProtocolJsonContext.Default.ConversationSession);
            session!.PermissionMode.Should().Be(PermissionMode.WorkspaceWrite, "HTTP callers cannot exceed the server's permission mode");

            // Last: HttpListener closes the connection after rejecting an unknown Host.
            using var rebinding = new HttpRequestMessage(HttpMethod.Get, "v1/status");
            rebinding.Headers.Host = $"attacker.example:{port}";
            using var rebindingResponse = await httpClient.SendAsync(rebinding, CancellationToken.None);
            // Rejected either by HttpListener's prefix matching (404) or by the server's own host check (403).
            rebindingResponse.StatusCode.Should().BeOneOf(System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.NotFound);
        }
        finally
        {
            serverCts.Cancel();
            await serverTask;
        }
    }

    /// <summary>
    /// Starts the server on a reserved port and waits until *this* server answers. If it fails to start (for
    /// example the port was taken by another process), retries on a new port instead of letting the test talk to
    /// whatever else is listening there.
    /// </summary>
    private static async Task<(int Port, Task ServerTask)> StartServerAsync(
        IWorkspaceHttpServer server,
        string workspaceRoot,
        CancellationToken cancellationToken,
        PermissionMode permissionMode = PermissionMode.WorkspaceWrite,
        PrimaryMode? primaryMode = null)
    {
        Exception? lastFailure = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var port = LoopbackPorts.Reserve();
            var serverTask = server.RunAsync(
                workspaceRoot,
                "127.0.0.1",
                port,
                new SharpClaw.Code.Runtime.Abstractions.RuntimeCommandContext(
                    WorkingDirectory: workspaceRoot,
                    Model: "default",
                    PermissionMode: permissionMode,
                    OutputFormat: OutputFormat.Json,
                    PrimaryMode: primaryMode),
                cancellationToken);

            using var probe = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromMilliseconds(500),
            };
            probe.DefaultRequestHeaders.Add("X-SharpClaw-Server-Token", "integration-test-server-token-32-characters");
            for (var poll = 0; poll < 50 && !serverTask.IsCompleted; poll++)
            {
                try
                {
                    using var response = await probe.GetAsync("v1/status", cancellationToken).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode && !serverTask.IsCompleted)
                    {
                        return (port, serverTask);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            if (!serverTask.IsCompleted)
            {
                throw new TimeoutException("Embedded workspace HTTP server did not become ready.");
            }

            try
            {
                await serverTask.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or InvalidOperationException)
            {
                // Bind failed (port in use); try another port.
                lastFailure = exception;
            }
        }

        throw new InvalidOperationException("The embedded workspace HTTP server could not bind to a free local port.", lastFailure);
    }

    private static string CreateTemporaryWorkspace()
    {
        var path = Path.Combine(Path.GetTempPath(), "sharpclaw-admin-server", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
