using FluentAssertions;
using SharpClaw.Code.Infrastructure.Abstractions;
using SharpClaw.Code.Infrastructure.Services;
using SharpClaw.Code.Memory.Services;
using SharpClaw.Code.UnitTests.Support;

namespace SharpClaw.Code.UnitTests.MemorySkillsGit;

/// <summary>
/// Covers the indexer's read step when a symlink is swapped in after enumeration has checked a path.
/// </summary>
public sealed class WorkspaceIndexSymlinkRaceTests : IDisposable
{
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), $"sharpclaw-index-race-{Guid.NewGuid():N}");
    private readonly string workspace;
    private readonly string outsideFile;

    public WorkspaceIndexSymlinkRaceTests()
    {
        workspace = Path.Combine(sandbox, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        var outside = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(outside);
        outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(outsideFile, "outside-secret");
    }

    [Fact]
    public async Task Regular_file_inside_the_workspace_should_be_read()
    {
        var file = Path.Combine(workspace, "src", "notes.md");
        await File.WriteAllTextAsync(file, "hello");

        var content = await Read(workspace, file);

        content.Should().Be("hello");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task File_swapped_for_a_symlink_after_enumeration_should_not_be_read(bool useKernelPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Creating symlinks needs elevated rights on Windows runners.
        }

        // Enumeration saw a regular file here; it is now a link to a file outside the workspace.
        var file = Path.Combine(workspace, "src", "notes.md");
        File.CreateSymbolicLink(file, outsideFile);

        var content = await Read(workspace, file, useKernelPath);

        content.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Directory_swapped_for_a_symlink_after_enumeration_should_not_be_read(bool useKernelPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Enumeration walked a real "lib" directory; it is now a link to a directory outside the workspace.
        var linkedDirectory = Path.Combine(workspace, "lib");
        Directory.CreateSymbolicLink(linkedDirectory, Path.GetDirectoryName(outsideFile)!);

        var content = await Read(workspace, Path.Combine(linkedDirectory, "secret.txt"), useKernelPath);

        content.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Workspace_opened_through_a_symlinked_root_should_still_be_read(bool useKernelPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var file = Path.Combine(workspace, "src", "notes.md");
        await File.WriteAllTextAsync(file, "hello");
        var linkedRoot = Path.Combine(sandbox, "linked-workspace");
        Directory.CreateSymbolicLink(linkedRoot, workspace);

        var content = await Read(linkedRoot, Path.Combine(linkedRoot, "src", "notes.md"), useKernelPath);

        content.Should().Be("hello");
    }

    [Fact]
    public async Task Missing_file_should_read_as_null()
    {
        var content = await Read(workspace, Path.Combine(workspace, "src", "gone.md"));

        content.Should().BeNull();
    }

    [Fact]
    public async Task Refresh_should_not_index_a_file_swapped_right_after_its_path_check()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var file = Path.Combine(workspace, "src", "notes.md");
        await File.WriteAllTextAsync(file, "inside");
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "kept.md"), "kept");
        var pathService = new SwapAfterCheckPathService(file, outsideFile);
        var store = new SqliteWorkspaceKnowledgeStore(
            new LocalFileSystem(),
            pathService,
            TestRuntimeStorageResolver.Create(Path.Combine(sandbox, "home"), pathService));

        var result = await new WorkspaceIndexService(new LocalFileSystem(), pathService, store)
            .RefreshAsync(workspace, CancellationToken.None);

        pathService.Swapped.Should().BeTrue();
        result.SkippedPaths.Should().Contain("src/notes.md");
        (await store.ListChunksAsync(workspace, CancellationToken.None)).Select(chunk => chunk.Content)
            .Should().Equal("kept");
    }

    /// <summary>Replaces one file with a link to another as soon as its path has been checked.</summary>
    private sealed class SwapAfterCheckPathService(string file, string target) : IPathService
    {
        private readonly PathService inner = new();

        public bool Swapped { get; private set; }

        public string GetCanonicalFullPath(string path)
        {
            var canonical = inner.GetCanonicalFullPath(path);
            if (!Swapped && Path.GetFileName(path) == Path.GetFileName(file))
            {
                Swapped = true;
                File.Delete(file);
                File.CreateSymbolicLink(file, target);
            }

            return canonical;
        }

        public string Combine(params string[] parts) => inner.Combine(parts);

        public string GetFullPath(string path) => inner.GetFullPath(path);

        public string GetCurrentDirectory() => inner.GetCurrentDirectory();

        public string? GetFileName(string path) => inner.GetFileName(path);

        public string GetTempPath() => inner.GetTempPath();
    }

    public void Dispose()
    {
        TestDirectoryCleanup.DeleteIfExists(sandbox, clearSqlitePools: true);
    }

    // useKernelPath false passes no canonical root, which forces the per-component link check used off Linux.
    private static Task<string?> Read(string root, string file, bool useKernelPath = true)
        => WorkspaceIndexService.ReadWorkspaceFileAsync(
            root,
            useKernelPath ? new PathService().GetCanonicalFullPath(root) : null,
            file,
            CancellationToken.None);
}
