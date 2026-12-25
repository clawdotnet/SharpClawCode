using Microsoft.Extensions.DependencyInjection;
using SharpClaw.Code.Cli;
using SharpClaw.Code.Commands;
using SharpClaw.Code.Protocol.Abstractions;
using SharpClaw.Code.Protocol.Commands;
using SharpClaw.Code.Protocol.Enums;

using var host = CliHostBuilder.BuildHost(args);
var renderer = host.Services.GetRequiredService<OutputRendererDispatcher>();
var format = args.Where((value, index) => index > 0 && args[index - 1] == "--output-format").LastOrDefault() == "json"
    || args.Contains("--output-format=json") ? OutputFormat.Json : OutputFormat.Text;
try
{
    // Commands own their runtime lifetime. ConsoleLifetime would cancel the REPL itself on Ctrl+C.
    return await host.Services.GetRequiredService<CliCommandFactory>()
        .InvokeAsync(args, host.Services.GetRequiredService<IRuntimeHostContextAccessor>());
}
catch (OperationCanceledException)
{
    await renderer.RenderCommandResultAsync(new CommandResult(false, 130, format, "Operation cancelled.", null), format, CancellationToken.None);
    return 130;
}
catch (Exception exception)
{
    await renderer.RenderCommandResultAsync(new CommandResult(false, 1, format, exception.Message, null), format, CancellationToken.None);
    return 1;
}
