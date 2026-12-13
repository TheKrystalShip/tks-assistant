using TheKrystalShip.Harness.Knowledge;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The one write function of the agent's knowledge: it writes only under the agent's folder, creates new files and replaces nothing but a Markdown document.</summary>
public sealed class AgentFolderTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "folder-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_state, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private AgentFolder Open(string agent = "kgsm") => AgentFolder.Open(_state, agent);

    private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    [Fact]
    public void The_folder_is_made_under_the_state_directory_by_the_agents_sanitised_id_and_never_by_the_id_as_a_path()
    {
        var plain = Open("kgsm");
        var hostile = Open("../../etc");

        plain.Root.Should().Be(Path.Combine(AgentFolder.RealPath(_state), "knowledge", "kgsm"));
        hostile.Root.Should().StartWith(Path.Combine(AgentFolder.RealPath(_state), "knowledge") + "/");
        Path.GetFileName(hostile.Root).Should().MatchRegex("^[A-Za-z0-9._-]+$").And.NotStartWith(".");
        AgentFolder.NameOf("a/b").Should().NotBe(AgentFolder.NameOf("a_b"), "two ids never share a folder");
        AgentFolder.NameOf("..").Should().NotBe("..").And.NotStartWith(".");
    }

    [Fact]
    public void A_file_is_created_new_in_the_folder_and_a_taken_name_is_refused_whatever_stands_there()
    {
        var folder = Open();
        folder.CreateFolder("games").Outcome.Should().Be(FolderOutcome.Done);

        folder.CreateFile("games/notes.md", Bytes("one")).Outcome.Should().Be(FolderOutcome.Done);
        var again = folder.CreateFile("games/notes.md", Bytes("two"));
        var onAFolder = folder.CreateFile("games", Bytes("x"));

        again.Outcome.Should().Be(FolderOutcome.Taken);
        onAFolder.Outcome.Should().Be(FolderOutcome.Taken);
        File.ReadAllText(Path.Combine(folder.Root, "games", "notes.md")).Should().Be("one", "a taken name is never replaced");
        folder.CreateFolder("games").Outcome.Should().Be(FolderOutcome.Taken);
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("games/../../escape.md")]
    [InlineData("/etc/escape.md")]
    [InlineData("games/./notes.md")]
    [InlineData("a\\b.md")]
    [InlineData(".hidden.md")]
    [InlineData("")]
    [InlineData("games//notes.md")]
    public void A_path_that_leaves_the_folder_or_is_not_plain_is_refused_and_nothing_is_written(string path)
    {
        var folder = Open();
        Directory.CreateDirectory(Path.Combine(folder.Root, "games"));

        folder.CreateFile(path, Bytes("x")).Outcome.Should().Be(FolderOutcome.Refused);
        folder.CreateFolder(path).Outcome.Should().Be(FolderOutcome.Refused);
        folder.Replace(path, Bytes("x")).Outcome.Should().Be(FolderOutcome.Refused);

        Directory.EnumerateFiles(_state, "escape*", SearchOption.AllDirectories).Should().BeEmpty();
        File.Exists(Path.Combine(Path.GetDirectoryName(folder.Root)!, "escape.md")).Should().BeFalse();
    }

    [Fact]
    public void A_symbolic_link_planted_in_the_folder_that_points_out_is_never_written_through()
    {
        var folder = Open();
        var outside = Path.Combine(_state, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.md"), "keep");
        Directory.CreateSymbolicLink(Path.Combine(folder.Root, "link"), outside);
        File.CreateSymbolicLink(Path.Combine(folder.Root, "doc.md"), Path.Combine(outside, "secret.md"));
        File.CreateSymbolicLink(Path.Combine(folder.Root, "dangling.md"), Path.Combine(outside, "nothing.md"));

        folder.CreateFile("link/new.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Refused);
        folder.CreateFolder("link/sub").Outcome.Should().Be(FolderOutcome.Refused);
        folder.Replace("link/secret.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Refused);
        folder.Replace("doc.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Refused);
        folder.CreateFile("doc.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Taken);
        folder.CreateFile("dangling.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Taken, "a link is a taken name, and is never followed");

        File.ReadAllText(Path.Combine(outside, "secret.md")).Should().Be("keep");
        File.Exists(Path.Combine(outside, "new.md")).Should().BeFalse();
        File.Exists(Path.Combine(outside, "nothing.md")).Should().BeFalse();
        folder.ReadMarkdown("doc.md").Should().BeNull("a link is not read through either");
    }

    [Fact]
    public void A_markdown_document_is_replaced_in_place_and_nothing_else_is_overwritten()
    {
        var folder = Open();
        folder.CreateFile("notes.md", Bytes("first, and longer")).Outcome.Should().Be(FolderOutcome.Done);
        folder.CreateFile("data.pdf", Bytes("pdf")).Outcome.Should().Be(FolderOutcome.Done);

        folder.Replace("notes.md", Bytes("second")).Outcome.Should().Be(FolderOutcome.Done);

        folder.ReadMarkdown("notes.md").Should().Be("second");
        folder.Replace("data.pdf", Bytes("x")).Outcome.Should().Be(FolderOutcome.NotMarkdown);
        folder.Replace("missing.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Missing);
        folder.CreateFolder("dir.md").Outcome.Should().Be(FolderOutcome.Done);
        folder.Replace("dir.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Missing, "a folder is not a document");
        File.ReadAllText(Path.Combine(folder.Root, "data.pdf")).Should().Be("pdf");
    }

    [Fact]
    public void A_file_in_a_folder_that_is_not_there_is_refused_as_missing()
    {
        Open().CreateFile("nowhere/notes.md", Bytes("x")).Outcome.Should().Be(FolderOutcome.Missing);
    }
}
