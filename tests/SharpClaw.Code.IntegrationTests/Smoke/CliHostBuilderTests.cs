using SharpClaw.Code.IntegrationTests.Fixtures;
using SharpClaw.Code.Cli.Composition;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Memory.Abstractions;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Models;
using SharpClaw.Code.Runtime;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Cli;
using SharpClaw.Code.Commands;

namespace SharpClaw.Code.IntegrationTests.Smoke;

/// <summary>
/// Verifies the CLI host bootstrap wiring.
/// </summary>
public sealed class CliHostBuilderTests
{
    /// <summary>
    /// Ensures the CLI host registers the command factory.
    /// </summary>
    [Fact]
    public async Task BuildHost_should_register_cli_command_factory()
    {
        using var host = CliHostBuilder.BuildHost();

        var commandFactory = host.Services.GetRequiredService<CliCommandFactory>();
        var rootCommand = await commandFactory.CreateRootCommandAsync();

        rootCommand.Description.Should().Be("SharpClaw Code CLI. Starts interactive mode when no command is supplied.");
    }

    /// <summary>
    /// Ensures ordinary CLI invocations never start the background prompt scheduler.
    /// </summary>
    [Fact]
    public void BuildHost_should_not_register_the_scheduled_prompt_runner()
    {
        using var host = CliHostBuilder.BuildHost();

        host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .Should().NotContain(service => service is SharpClaw.Code.Runtime.Workflow.ScheduledPromptRunner);
    }

    /// <summary>CLI tenant options isolate both project and user memory.</summary>
    [Fact]
    public async Task Memory_commands_honor_the_CLI_tenant()
    {
        var root = Directory.CreateTempSubdirectory("sharpclaw-cli-tenant-").FullName;
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
            var profile = new TemporaryUserProfile(Path.Combine(root, "user"));
            var storage = Path.Combine(root, "storage");
            using var services = new ServiceCollection().AddSharpClawRuntime().AddSharpClawCli()
                .AddSingleton<IUserProfilePaths>(profile).BuildServiceProvider();
            var cli = services.GetRequiredService<CliCommandFactory>();
            var host = services.GetRequiredService<IRuntimeHostContextAccessor>();
            var memory = services.GetRequiredService<IPersistentMemoryStore>();
            Task<int> Invoke(string tenant, params string[] command)
                => cli.InvokeAsync([.. command, "--cwd", workspace, "--tenant-id", tenant, "--storage-root", storage], host);
            foreach (var tenant in new[] { "team+a", "team-a" })
            {
                (await Invoke(tenant, "memory", "save", tenant)).Should().Be(0);
                (await Invoke(tenant, "memory", "save", "--scope", "User", tenant)).Should().Be(0);
                using var scope = host.BeginScope(new("reader", tenant, storage));
                (await memory.ListAsync(workspace, MemoryScope.Project, null, 20, default)).Select(m => m.Content).Should().Equal(tenant);
                (await memory.ListAsync(workspace, MemoryScope.User, null, 20, default)).Select(m => m.Content).Should().Equal(tenant);
            }
            using var firstTenant = host.BeginScope(new("reader", "team+a", storage));
            (await memory.ListAsync(workspace, MemoryScope.User, null, 20, default)).Select(m => m.Content).Should().Equal("team+a");
        }
        finally { Directory.Delete(root, true); }
    }
}
