using LibGit2Sharp;
using Papyra.Api.Storage;
using Repository = LibGit2Sharp.Repository;

namespace Papyra.Tests;

public sealed class GitRestoreLinkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "papyra-restore-links-" + Guid.NewGuid().ToString("N"));

    private string Remote => Path.Combine(_root, "remote.git");
    private string Outside => Path.Combine(_root, "outside");
    private string Dest => Path.Combine(_root, "staged", "checkout");

    public GitRestoreLinkTests()
    {
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(Outside, "secret.md"), "someone else's note");
        Repository.Init(Remote, isBare: true);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private void Publish(params (string Path, byte[] Content, Mode Mode)[] entries)
    {
        using var repo = new Repository(Remote);
        var tree = new TreeDefinition();
        foreach (var entry in entries)
            tree.Add(entry.Path, repo.ObjectDatabase.CreateBlob(new MemoryStream(entry.Content)), entry.Mode);
        var who = new Signature("fixture", "fixture@example.invalid", DateTimeOffset.UnixEpoch);
        var commit = repo.ObjectDatabase.CreateCommit(who, who, "fixture", repo.ObjectDatabase.CreateTree(tree), [], false);
        repo.Refs.Add("refs/heads/main", commit.Id);
        repo.Refs.UpdateTarget("HEAD", "refs/heads/main");
    }

    private static byte[] Text(string value) => System.Text.Encoding.UTF8.GetBytes(value);

    private string[] Staged() => Directory
        .EnumerateFileSystemEntries(Dest, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(Dest, p).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();

    [Fact]
    public void Links_in_the_repository_are_left_out_of_the_restore()
    {
        Publish(
            ("notes/real.md", Text("An ordinary note."), Mode.NonExecutableFile),
            ("notes/leak.md", Text(Path.Combine(Outside, "secret.md")), Mode.SymbolicLink),
            ("media/linked", Text(Outside), Mode.SymbolicLink),
            ("notes/up.md", Text("../../../outside/secret.md"), Mode.SymbolicLink));

        Assert.Null(GitSyncService.CloneForRestore(Remote, "main", null, Dest));

        Assert.Equal(["media", "notes", "notes/real.md"], Staged());
    }

    [Fact]
    public void Ordinary_files_arrive_byte_for_byte()
    {
        var picture = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF };
        Publish(
            ("papyra-backup.json", Text("{}"), Mode.NonExecutableFile),
            ("notes/deep/er/a note.md", Text("line one\r\nline two\n"), Mode.NonExecutableFile),
            ("media/pic.png", picture, Mode.ExecutableFile),
            (".gitignore", Text("x"), Mode.NonExecutableFile));

        Assert.Null(GitSyncService.CloneForRestore(Remote, "main", null, Dest));

        Assert.Equal(picture, File.ReadAllBytes(Path.Combine(Dest, "media", "pic.png")));
        Assert.Equal("line one\r\nline two\n", File.ReadAllText(Path.Combine(Dest, "notes", "deep", "er", "a note.md")));
        Assert.True(File.Exists(Path.Combine(Dest, "papyra-backup.json")));
        Assert.True(File.Exists(Path.Combine(Dest, ".gitignore")));
    }

    [Fact]
    public void The_branch_asked_for_is_the_one_restored()
    {
        Publish(("notes/main.md", Text("main"), Mode.NonExecutableFile));
        using (var repo = new Repository(Remote))
        {
            var tree = new TreeDefinition();
            tree.Add("notes/other.md", repo.ObjectDatabase.CreateBlob(new MemoryStream(Text("other"))), Mode.NonExecutableFile);
            var who = new Signature("fixture", "fixture@example.invalid", DateTimeOffset.UnixEpoch);
            var commit = repo.ObjectDatabase.CreateCommit(who, who, "fixture", repo.ObjectDatabase.CreateTree(tree), [], false);
            repo.Refs.Add("refs/heads/other", commit.Id);
        }

        Assert.Null(GitSyncService.CloneForRestore(Remote, "other", null, Dest));

        Assert.Equal(["notes", "notes/other.md"], Staged());
    }

    [Fact]
    public void Nothing_from_the_download_is_left_behind()
    {
        Publish(("notes/real.md", Text("An ordinary note."), Mode.NonExecutableFile));

        Assert.Null(GitSyncService.CloneForRestore(Remote, "main", null, Dest));

        Assert.Equal([Dest], Directory.GetDirectories(Path.GetDirectoryName(Dest)!));
        Assert.False(Directory.Exists(Path.Combine(Dest, ".git")));
    }
}
