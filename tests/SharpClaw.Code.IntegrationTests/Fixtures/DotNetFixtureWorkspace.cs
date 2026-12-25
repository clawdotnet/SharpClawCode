using System.Xml.Linq;
using SharpClaw.Code.Infrastructure.Models;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Memory.Abstractions;
using SharpClaw.Code.Memory.Services;
using SharpClaw.Code.Protocol.Models;

namespace SharpClaw.Code.IntegrationTests.Fixtures;

/// <summary>Copies the checked-in fixture and explicitly provisions assets using a local empty package feed.</summary>
internal sealed class DotNetFixtureWorkspace : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "sharpclaw-dotnet-fixture-" + Guid.NewGuid().ToString("N"));
    internal DotNetWorkspaceSemanticService Service { get; }
    internal RecordingAuthorization Authorization { get; } = new();

    private DotNetFixtureWorkspace()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "DotNetFixture");
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(Root, Path.GetRelativePath(source, path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(path, destination);
        }
        UseCentralPackageVersions(Path.Combine(Root, "Fixture.Tests", "Fixture.Tests.csproj"));
        var fileSystem = new LocalFileSystem();
        var pathService = new PathService();
        Service = new DotNetWorkspaceSemanticService(fileSystem, pathService, new DotNetWorkspaceTargetResolver(fileSystem, pathService));
    }

    /// <summary>
    /// The fixture restores from an empty feed, so it can only use package versions this repository already restored.
    /// Taking them from the central list keeps package updates from breaking it.
    /// </summary>
    private static void UseCentralPackageVersions(string projectPath)
    {
        var versions = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "CentralPackageVersions.xml"))
            .Descendants("PackageVersion")
            .ToDictionary(element => element.Attribute("Include")!.Value, element => element.Attribute("Version")!.Value, StringComparer.OrdinalIgnoreCase);
        var project = XDocument.Load(projectPath);
        foreach (var reference in project.Descendants("PackageReference"))
        {
            reference.SetAttributeValue("Version", versions[reference.Attribute("Include")!.Value]);
        }

        project.Save(projectPath);
    }

    internal static async Task<DotNetFixtureWorkspace> CreateAsync(bool includeTests = false)
    {
        var fixture = new DotNetFixtureWorkspace();
        try
        {
            if (includeTests)
            {
                var solution = Path.Combine(fixture.Root, "Fixture.slnx");
                await File.WriteAllTextAsync(solution, (await File.ReadAllTextAsync(solution)).Replace("</Solution>", "  <Project Path=\"Fixture.Tests/Fixture.Tests.csproj\" />\n</Solution>", StringComparison.Ordinal));
            }
            await fixture.RestoreAsync();
            return fixture;
        }
        catch { fixture.Dispose(); throw; }
    }

    internal async Task RestoreAsync()
    {
        var feed = Path.Combine(Root, "empty-feed");
        Directory.CreateDirectory(feed);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var result = await new ProcessRunner(new SystemClock()).RunAsync(new ProcessRunRequest("dotnet", ["restore", "Fixture.slnx", "--source", feed, "-p:NuGetAudit=false", "--disable-build-servers", "-m:1", "-nodeReuse:false"], Root, null), timeout.Token);
        if (result.ExitCode != 0) throw new InvalidOperationException(result.StandardOutput + result.StandardError);
    }

    public void Dispose()
    {
        Service.Dispose();
        DeleteWithRetry(Root);
    }

    /// <summary>
    /// Child processes launched by a test (for example a stdio MCP server the client force-killed after its
    /// shutdown timeout) can keep files such as SQLite databases open for a moment after they exit; on Windows
    /// that makes an immediate recursive delete fail with a sharing violation. Retry briefly before giving up.
    /// </summary>
    private static void DeleteWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && attempt < 50)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Thread.Sleep(200);
            }
        }
    }

    internal sealed class RecordingAuthorization : IDotNetWorkspaceEvaluationAuthorization
    {
        internal int Calls { get; private set; }
        internal bool Allowed { get; set; } = true;
        public Task<bool> AuthorizeAsync(DotNetWorkspaceRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(Allowed);
        }
    }
}
