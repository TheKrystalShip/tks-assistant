using System.Net;
using System.Net.Http.Json;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The knowledge's routes: the operators' alone, the agent's folder written through one function, directories added and taken out without ever deleting.</summary>
public sealed class KnowledgeRoutesTests : IDisposable
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "knowledge-dir-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relative, string text)
    {
        var full = Path.Combine(_directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync(type))!;
    }

    private static async Task<HarnessError> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync(Json.HarnessError))!;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) => body switch
    {
        KnowledgePath p => client.PostAsJsonAsync(path, p, Json.KnowledgePath),
        KnowledgeDirectoryAdd d => client.PostAsJsonAsync(path, d, Json.KnowledgeDirectoryAdd),
        KnowledgeDocumentWrite w => client.PostAsJsonAsync(path, w, Json.KnowledgeDocumentWrite),
        _ => throw new NotSupportedException(),
    };

    // ---- who may ------------------------------------------------------------------------------

    [Fact]
    public async Task Every_route_refuses_a_caller_the_front_did_not_mark_an_operator()
    {
        await using var fx = new HarnessFixture();
        using var plain = fx.Client();
        using var operators = fx.OperatorClient();

        foreach (var path in new[] { "/knowledge", "/knowledge/agents", "/knowledge/browse?path=/", "/knowledge/drafts", "/knowledge/sources/folder/entries" })
        {
            var refused = await plain.GetAsync(path);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            (await ErrorOf(refused)).Message.Should().Contain("operators");
            (await operators.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK, path);
        }

        (await plain.PostAsync("/knowledge/folder/upload?folder=&name=a.md", new ByteArrayContent([1]))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await plain.PostAsJsonAsync("/knowledge/folder/folders", new KnowledgePath { Path = "x" }, Json.KnowledgePath)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await plain.DeleteAsync("/knowledge/sources/dir-1")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Directory.Exists(Path.Combine(fx.Root, "knowledge", "kgsm", "x")).Should().BeFalse();
    }

    [Fact]
    public async Task The_agents_of_the_host_are_listed_with_what_each_knowledge_holds()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();
        (await PostAsync(operators, "/knowledge/folder/documents", new KnowledgeDocumentWrite { Path = "a.md", Text = "# A\n\nText.\n" })).EnsureSuccessStatusCode();

        var agents = await ReadAsync(await operators.GetAsync("/knowledge/agents"), Json.KnowledgeAgentList);

        agents.Agents.Select(a => (a.Agent, a.Title)).Should().Equal(("kgsm", "KGSM"), ("movies", "Movies"));
        agents.Agents[0].Should().Match<KnowledgeAgent>(a => a.Sources == 1 && a.Documents == 1 && a.Drafts == 0);
        agents.Agents[1].Documents.Should().Be(0);
    }

    // ---- the agent's folder --------------------------------------------------------------------

    [Fact]
    public async Task The_folder_takes_new_folders_documents_and_uploads_and_edits_only_a_markdown_document_in_place()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient(subject: "rae");

        (await PostAsync(operators, "/knowledge/folder/folders", new KnowledgePath { Path = "games" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync(operators, "/knowledge/folder/folders", new KnowledgePath { Path = "games" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var made = await ReadAsync(
            await PostAsync(operators, "/knowledge/folder/documents", new KnowledgeDocumentWrite { Path = "games/valheim", Text = "# Valheim\n\n## Ports\n\nUDP 2456.\n" }),
            Json.KnowledgeDocumentRow);
        (made.Path, made.State, made.Passages > 0, made.EditedBy).Should().Be(("games/valheim.md", "read", true, "rae"));
        var taken = await PostAsync(operators, "/knowledge/folder/documents", new KnowledgeDocumentWrite { Path = "games/valheim.md", Text = "other" });
        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOf(taken)).Error.Should().Be(HarnessErrors.Conflict);

        var uploaded = await operators.PostAsync("/knowledge/folder/upload?folder=games&name=ports.txt", new ByteArrayContent("Port 2456\n"u8.ToArray()));
        (await ReadAsync(uploaded, Json.KnowledgeDocumentRow)).Path.Should().Be("games/ports.txt");
        var again = await operators.PostAsync("/knowledge/folder/upload?folder=games&name=ports.txt", new ByteArrayContent("Replaced"u8.ToArray()));
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        File.ReadAllText(Path.Combine(fx.Root, "knowledge", "kgsm", "games", "ports.txt")).Should().Be("Port 2456\n");

        using var put = new HttpRequestMessage(HttpMethod.Put, "/knowledge/folder/documents")
        {
            Content = JsonContent.Create(new KnowledgeDocumentWrite { Path = "games/valheim.md", Text = "# Valheim\n\n## Ports\n\nUDP 2456 to 2458.\n" }, Json.KnowledgeDocumentWrite),
        };
        (await ReadAsync(await operators.SendAsync(put), Json.KnowledgeDocumentRow)).Path.Should().Be("games/valheim.md");
        var edited = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/document?path=games/valheim.md"), Json.KnowledgeDocument);
        edited.Markdown.Should().Contain("2458");
        edited.Passages.Should().ContainSingle(p => p.Text.Contains("2458"));

        using var notMarkdown = new HttpRequestMessage(HttpMethod.Put, "/knowledge/folder/documents")
        {
            Content = JsonContent.Create(new KnowledgeDocumentWrite { Path = "games/ports.txt", Text = "x" }, Json.KnowledgeDocumentWrite),
        };
        (await operators.SendAsync(notMarkdown)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var entries = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/entries"), Json.KnowledgeEntryList);
        entries.Folders.Should().ContainSingle(f => f.Path == "games" && f.Documents == 2);
        var inside = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/entries?path=games"), Json.KnowledgeEntryList);
        inside.Documents.Select(d => d.Name).Should().Equal("ports.txt", "valheim.md");
        inside.More.Should().BeFalse();
    }

    [Fact]
    public async Task A_path_that_leaves_the_folder_is_refused_on_every_write_route()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();

        (await PostAsync(operators, "/knowledge/folder/folders", new KnowledgePath { Path = "../outside" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(operators, "/knowledge/folder/documents", new KnowledgeDocumentWrite { Path = "/tmp/outside.md", Text = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(operators, "/knowledge/folder/documents", new KnowledgeDocumentWrite { Path = "a/../../outside.md", Text = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await operators.PostAsync("/knowledge/folder/upload?folder=..&name=outside.bin", new ByteArrayContent([1]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await operators.PostAsync("/knowledge/folder/upload?folder=&name=..%2Foutside.bin", new ByteArrayContent([1]))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        Directory.EnumerateFiles(fx.Root, "outside*", SearchOption.AllDirectories).Should().BeEmpty();
        Directory.Exists(Path.Combine(fx.Root, "outside")).Should().BeFalse();
    }

    [Fact]
    public async Task An_upload_over_the_limit_is_refused_with_413()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();

        var refused = await operators.PostAsync(
            "/knowledge/folder/upload?folder=&name=big.bin", new ByteArrayContent(new byte[KnowledgeUploads.MaxBytes + 1]));

        refused.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        File.Exists(Path.Combine(fx.Root, "knowledge", "kgsm", "big.bin")).Should().BeFalse();
    }

    // ---- added directories ---------------------------------------------------------------------

    [Fact]
    public async Task A_directory_is_added_read_only_refused_when_it_overlaps_a_source_and_removed_without_touching_it()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient(subject: "rae");
        var file = Write("manuals/valheim.md", "# Valheim\n\n## Ports\n\nUDP 2456.\n");
        Write("manuals/deep/notes.txt", "Notes on the server.\n");

        var added = await ReadAsync(
            await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "manuals"), Subject = "Valheim", Kind = "settings" }),
            Json.KnowledgeSource);
        (added.Kind, added.Root, added.Subject, added.KindLabel, added.AddedBy).Should().Be(
            (KnowledgeSourceKinds.Directory, Path.Combine(_directory, "manuals"), "Valheim", "settings", "rae"));
        await fx.RunKnowledgeAsync();

        var list = await ReadAsync(await operators.GetAsync("/knowledge"), Json.KnowledgeSourceList);
        list.Sources.Select(s => s.Kind).Should().Equal(KnowledgeSourceKinds.Folder, KnowledgeSourceKinds.Directory);
        list.Sources[1].Should().Match<KnowledgeSource>(s => s.Documents == 2 && s.Read == 2 && s.Folders == 1 && s.ReadAt != null);
        var document = await ReadAsync(
            await operators.GetAsync($"/knowledge/sources/{added.Id}/document?path=valheim.md"), Json.KnowledgeDocument);
        (document.Editable, document.Markdown, document.Subject, document.SubjectFrom, document.Kind).Should().Be((false, null, "Valheim", "source", "settings"));

        var inside = await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "manuals", "deep") });
        var above = await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = _directory });
        var same = await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "manuals") + "/" });
        var folder = await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(fx.Root, "knowledge") });
        foreach (var refused in new[] { inside, above, same, folder })
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOf(inside)).Message.Should().Contain("manuals");
        (await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = "relative/dir" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "nowhere") })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await operators.DeleteAsync("/knowledge/sources/folder")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await operators.DeleteAsync($"/knowledge/sources/{added.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await operators.DeleteAsync($"/knowledge/sources/{added.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        File.ReadAllText(file).Should().Contain("UDP 2456");
        fx.Services.GetRequiredService<EmbeddingEngine>().ListCollections("kgsm").Select(c => c.Spec.Name).Should().Equal("folder");
    }

    [Fact]
    public async Task Removing_a_file_or_folder_takes_it_out_of_the_index_and_never_off_the_disk_and_putting_it_back_reads_it_again()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient(subject: "rae");
        var star = Write("docs/a*b.md", "# Star\n\n## Star name\n\nWombat star.\n");
        Write("docs/axb.md", "# Plain\n\n## Plain name\n\nWombat plain.\n");
        Write("docs/sub/c.md", "# Sub\n\n## Sub name\n\nWombat sub.\n");
        var added = await ReadAsync(await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "docs") }), Json.KnowledgeSource);
        await fx.RunKnowledgeAsync();
        var engine = fx.Services.GetRequiredService<EmbeddingEngine>();
        engine.ListFiles("kgsm", added.Id)!.Total.Should().Be(3);

        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/remove", new KnowledgePath { Path = "a*b.md" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/remove", new KnowledgePath { Path = "sub" })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var entries = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/entries"), Json.KnowledgeEntryList);
        entries.Documents.Select(d => d.Name).Should().Equal("axb.md");
        entries.Folders.Should().BeEmpty();
        entries.Removed.Select(r => (r.Path, r.RemovedBy)).Should().Equal(("a*b.md", "rae"), ("sub", "rae"));
        engine.GetCollection(added.Id, "kgsm")!.Files.Should().Be(1);
        File.Exists(star).Should().BeTrue("removing never deletes");
        Directory.Exists(Path.Combine(_directory, "docs", "sub")).Should().BeTrue();

        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/put-back", new KnowledgePath { Path = "a*b.md" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/put-back", new KnowledgePath { Path = "a*b.md" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var back = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/entries"), Json.KnowledgeEntryList);
        back.Documents.Select(d => d.Name).Should().Equal("a*b.md", "axb.md");
        back.Removed.Select(r => r.Path).Should().Equal("sub");
    }

    [Fact]
    public async Task Labels_are_set_on_a_source_a_folder_and_a_document_and_each_says_where_a_label_comes_from()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();
        Write("valheim/join.md", "# Join\n\n## Join\n\nOpen the port.\n");
        Write("valheim/world.md", "# World\n\n## World\n\nThe name.\n");
        var added = await ReadAsync(await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = _directory }), Json.KnowledgeSource);
        await fx.RunKnowledgeAsync();
        async Task<HttpResponseMessage> Label(string path, string? subject, string? kind) =>
            await operators.PutAsJsonAsync($"/knowledge/sources/{added.Id}/labels", new KnowledgeLabels { Path = path, Subject = subject, Kind = kind }, Json.KnowledgeLabels);

        (await Label("", "Games", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Label("valheim", "Valheim", "trouble")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Label("valheim/world.md", null, "settings")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var join = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/document?path=valheim/join.md"), Json.KnowledgeDocument);
        var world = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/document?path=valheim/world.md"), Json.KnowledgeDocument);
        (join.Subject, join.SubjectFrom, join.Kind, join.KindFrom).Should().Be(("Valheim", "folder", "trouble", "folder"));
        (world.Subject, world.SubjectFrom, world.Kind, world.KindFrom).Should().Be(("Valheim", "folder", "settings", "document"));
        var folders = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/entries"), Json.KnowledgeEntryList);
        folders.Folders.Should().ContainSingle(f => f.Path == "valheim" && f.Subject == "Valheim" && f.Kind == "trouble");
        (await ReadAsync(await operators.GetAsync("/knowledge"), Json.KnowledgeSourceList)).Sources[1].Subject.Should().Be("Games");

        (await Label("valheim/world.md", "", "")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var cleared = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/document?path=valheim/world.md"), Json.KnowledgeDocument);
        (cleared.Kind, cleared.KindFrom).Should().Be(("trouble", "folder"));
        (await Label("../x", "a", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_machines_directories_are_listed_without_reading_a_file_and_those_that_are_sources_are_marked()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();
        Write("a/one.txt", "1");
        Write("a/b/two.txt", "2");
        Write("c/three.txt", "3");
        Directory.CreateDirectory(Path.Combine(_directory, ".hidden"));
        await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "a", "b") });

        var browse = await ReadAsync(await operators.GetAsync("/knowledge/browse?path=" + Uri.EscapeDataString(_directory)), Json.KnowledgeBrowse);

        browse.Path.Should().Be(_directory);
        browse.Parent.Should().Be(Path.GetDirectoryName(_directory));
        browse.Entries.Select(e => (e.Name, e.Files, e.Added)).Should().Equal(("a", 1, true), ("c", 1, false));
        (await operators.GetAsync("/knowledge/browse?path=" + Uri.EscapeDataString(Path.Combine(_directory, "nowhere")))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadAsync(await operators.GetAsync("/knowledge/browse"), Json.KnowledgeBrowse)).Path.Should().Be("/");
    }

    // ---- reading again, descriptions, pictures ---------------------------------------------------

    [Fact]
    public async Task Reading_again_marks_a_failed_file_to_be_tried_and_the_runner_reads_it()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();
        Write("m/a.md", "# A\n\n## A\n\nText.\n");
        var added = await ReadAsync(await PostAsync(operators, "/knowledge/directories", new KnowledgeDirectoryAdd { Path = Path.Combine(_directory, "m") }), Json.KnowledgeSource);
        await fx.RunKnowledgeAsync();
        File.WriteAllText(Path.Combine(_directory, "m", "a.md"), "# A\n\n## A\n\nChanged text.\n");

        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/read", new KnowledgePath())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync(operators, $"/knowledge/sources/{added.Id}/read", new KnowledgePath { Path = "a.md" })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await fx.RunKnowledgeAsync();

        var document = await ReadAsync(await operators.GetAsync($"/knowledge/sources/{added.Id}/document?path=a.md"), Json.KnowledgeDocument);
        document.Passages.Should().ContainSingle(p => p.Text.Contains("Changed text."));
        (await PostAsync(operators, "/knowledge/sources/nope/read", new KnowledgePath())).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_image_reader_describes_a_waiting_picture_and_an_operators_description_is_never_replaced()
    {
        await using var fx = new HarnessFixture();
        using var operators = fx.OperatorClient();
        var folder = await fx.Services.GetRequiredService<AgentKnowledge>().FolderAsync("kgsm");
        folder.CreateFile("pass.png", [137, 80, 78, 71]).Outcome.Should().Be(FolderOutcome.Done);
        folder.CreateFile("ours.png", [137, 80, 78, 72]).Outcome.Should().Be(FolderOutcome.Done);
        await fx.RunKnowledgeAsync();
        var waiting = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/document?path=pass.png"), Json.KnowledgeDocument);
        waiting.State.Should().Be(KnowledgeFileStates.Waiting);
        (await operators.PutAsJsonAsync(
            "/knowledge/sources/folder/description", new KnowledgeDescription { Path = "ours.png", Text = "Our dog." }, Json.KnowledgeDescription))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        fx.Scheduler.Enqueue(Steps.Say("Gate B12\nIt is: a boarding pass"));

        var pass = await fx.Services.GetRequiredService<LocalHarness>().KnowledgePassAsync("kgsm", 10, null, CancellationToken.None);

        pass.Described.Should().Be(1);
        var described = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/document?path=pass.png"), Json.KnowledgeDocument);
        (described.State, described.DescriptionBy).Should().Be((KnowledgeFileStates.Read, "reader"));
        described.Description.Should().Contain("Gate B12");
        var ours = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/document?path=ours.png"), Json.KnowledgeDocument);
        (ours.DescriptionBy, ours.Description).Should().Be(("operator", "Our dog."));
        (await operators.DeleteAsync("/knowledge/sources/folder/description?path=ours.png")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await operators.PutAsJsonAsync(
            "/knowledge/sources/folder/description", new KnowledgeDescription { Path = "ours.png", Text = new string('x', 4001) }, Json.KnowledgeDescription))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_pass_gives_up_on_pictures_after_the_reader_fails_in_a_row_and_leaves_them_waiting()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:KnowledgePictureFailures"] = "2" });
        var folder = await fx.Services.GetRequiredService<AgentKnowledge>().FolderAsync("kgsm");
        for (var i = 1; i <= 4; i++)
            folder.CreateFile($"p{i}.png", [137, 80, 78, (byte)i]).Outcome.Should().Be(FolderOutcome.Done);
        await fx.RunKnowledgeAsync();
        fx.Scheduler.Enqueue(Steps.Fail("down"), Steps.Fail("down"), Steps.Fail("down"), Steps.Fail("down"));

        var pass = await fx.Services.GetRequiredService<LocalHarness>().KnowledgePassAsync("kgsm", 10, null, CancellationToken.None);

        pass.Described.Should().Be(0);
        pass.Waiting.Should().Be(4);
    }

    // ---- the move ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_draft_of_the_knowledge_is_nobodys_memory()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await fx.Services.GetRequiredService<IMemoryStore>().WriteAsync(
            MemoryOwners.Knowledge,
            new MemoryRecord("kn-draft", "Valheim: draft", "Not yet.", fx.Clock.GetUtcNow(), null, "kgsm", Always: false)
            {
                ProposedDay = new DateOnly(2026, 10, 20),
                Knowledge = new KnowledgeInfo(true, null, "Notes", null, null, null, false, null, KnowledgeWriters.Person, null),
            });
        using var client = fx.Client();
        const string Nobody = MemoryOwners.Knowledge;

        foreach (var asked in new[]
        {
            await client.GetAsync(HarnessRoutes.Memories(Nobody)),
            await client.PostAsync(HarnessRoutes.Memory(Nobody, "kn-draft") + "/read", null),
            await client.PostAsJsonAsync(HarnessRoutes.MemoryProposal(Nobody, "kn-draft"), new MemoryProposalAnswer { Accept = true }, Json.MemoryProposalAnswer),
            await client.PostAsync(HarnessRoutes.MemoryEnd(Nobody, "kn-draft"), null),
        })
            asked.StatusCode.Should().Be(HttpStatusCode.BadRequest, asked.RequestMessage!.RequestUri!.PathAndQuery);

        (await fx.Services.GetRequiredService<IMemoryStore>().GetAsync(Nobody, "kgsm", "kn-draft"))!.Until.Should().BeNull();
    }

    [Fact]
    public async Task Confirmed_sections_of_an_earlier_version_move_once_into_documents_per_subject_and_kind_and_drafts_stay()
    {
        var root = Path.Combine(Path.GetTempPath(), "move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "state.db");
        var store = new SqliteMemoryStore(Options.Create(new ConversationOptions { DatabasePath = database }));
        var credit = new KnowledgeCredit("Valheim guide", "https://example.org/valheim", "CC BY-NC-SA 3.0", "From the Valheim wiki");
        MemoryRecord Section(string key, string heading, string text, string? subject, string? kind, bool draft = false) =>
            new(key, heading, text, DateTimeOffset.UnixEpoch.AddSeconds(key.Length), null, "kgsm", Always: false)
            {
                Knowledge = new KnowledgeInfo(draft, subject, subject is null ? "Notes" : "Valheim guide", subject is null ? null : credit, draft ? "wu-1" : null, null, false, null, KnowledgeWriters.Person, kind),
            };
        await store.WriteAsync(MemoryOwners.Knowledge, Section("kn-v-join", "Valheim: friends cannot join", "Open the port.", "Valheim", "trouble"));
        await store.WriteAsync(MemoryOwners.Knowledge, Section("kn-v-world", "Valheim: world name", "A launch argument.", "Valheim", "settings"));
        await store.WriteAsync(MemoryOwners.Knowledge, Section("kn-v-lags", "Valheim: lags", "Lower the size.", "Valheim", "trouble"));
        await store.WriteAsync(MemoryOwners.Knowledge, Section("kn-general", "Servers: restart", "Use the panel.", null, null));
        await store.WriteAsync(MemoryOwners.Knowledge, Section("kn-draft", "Valheim: draft", "Not yet.", "Valheim", "trouble", draft: true));
        SqliteConnection.ClearAllPools();

        await using (var fx = new HarnessFixture(new Dictionary<string, string?> { ["Conversation:DatabasePath"] = database }))
        {
            await fx.RunKnowledgeAsync();
            using var operators = fx.OperatorClient();
            var folders = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/entries"), Json.KnowledgeEntryList);
            folders.Folders.Select(f => (f.Path, f.Documents)).Should().BeEquivalentTo([("valheim", 2), ("general", 1)]);
            var valheim = await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/entries?path=valheim"), Json.KnowledgeEntryList);
            valheim.Documents.Select(d => (d.Name, d.Subject, d.Kind, d.Passages > 0)).Should().BeEquivalentTo(
                [("valheim-guide-settings.md", "Valheim", "settings", true), ("valheim-guide-trouble.md", "Valheim", "trouble", true)]);
            var trouble = await ReadAsync(
                await operators.GetAsync("/knowledge/sources/folder/document?path=valheim/valheim-guide-trouble.md"), Json.KnowledgeDocument);
            trouble.Markdown.Should().Be("# Valheim guide\n\n## Valheim: friends cannot join\n\nOpen the port.\n\n## Valheim: lags\n\nLower the size.\n");
            trouble.Attribution.Should().BeEquivalentTo(new KnowledgeAttribution { Title = "Valheim guide", Address = "https://example.org/valheim", Licence = "CC BY-NC-SA 3.0", Credit = "From the Valheim wiki" });
            var remaining = await fx.Services.GetRequiredService<IMemoryStore>().ListAsync(MemoryOwners.Knowledge, "kgsm");
            remaining.Select(m => m.Key).Should().Equal("kn-draft");
            (await ReadAsync(await operators.GetAsync("/knowledge/drafts"), Json.KnowledgeDrafts)).WriteUps.Should().ContainSingle();
        }

        // A second start moves nothing and adds nothing.
        await using (var again = new HarnessFixture(new Dictionary<string, string?> { ["Conversation:DatabasePath"] = database }))
        {
            await again.RunKnowledgeAsync();
            using var operators = again.OperatorClient();
            (await ReadAsync(await operators.GetAsync("/knowledge/sources/folder/entries?path=valheim"), Json.KnowledgeEntryList)).Documents.Should().HaveCount(2);
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}
