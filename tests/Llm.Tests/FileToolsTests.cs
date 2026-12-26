using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The file tools over a file space: what read, grep and glob write for every kind of mount, the edit's rule, and the
/// change a write hands its mount.
/// </summary>
public class FileToolsTests
{
    private static readonly string Log = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"entry {i:00}"));

    private static TextMount Attachments(params TextFile[] files) =>
        new(FileTools.AttachmentsPath, "the files the person attached", _ => Task.FromResult<IReadOnlyList<TextFile>>(files));

    private static TextMount Results() => new(FileTools.ResultsPath, FileTools.ResultsAbout, _ => Task.FromResult<IReadOnlyList<TextFile>>(
    [
        new TextFile("tc_10", "ten\nalpha", 9, "webfetch"),
        new TextFile("tc_2", "two\nbeta", 8, "list_servers"),
    ]));

    private static TextMount Skills() =>
        new(FileTools.SkillsPath, "your skills", _ => Task.FromResult<IReadOnlyList<TextFile>>([new TextFile("cook/SKILL.md", "first\nthen", 10)]));

    private static TextFile File(string path, string text, string? label = null) => new(path, text, text.Length, label);

    private static Task<ToolOutput> Run(string tool, string arguments, params IFileMount[] mounts) =>
        FileTools.ExecuteAsync(new LlmToolCall(new Tool(tool), ToolArguments.Parse(arguments), "tc_9"), mounts, CancellationToken.None);

    // ---- paths --------------------------------------------------------------------------------

    [Theory]
    [InlineData("SKILL.md", "/skills/cook", true)]
    [InlineData("./SKILL.md", "/skills/cook", true)]
    [InlineData("../cook/SKILL.md", "/skills/cook", true)]
    [InlineData("skills/cook/SKILL.md", "/skills/cook", true)]
    [InlineData("/SKILL.md", "/skills/cook", false)]
    [InlineData("SKILL.md", "/home", false)]
    [InlineData("SKILL.md", null, false)]
    public async Task A_relative_path_is_taken_from_the_folder_commands_start_in(string path, string? directory, bool found)
    {
        var read = await FileTools.ExecuteAsync(
            new LlmToolCall(new Tool("read"), ToolArguments.Parse($$"""{"path":"{{path}}"}"""), "tc_9"), [Skills()], CancellationToken.None,
            directory: directory);

        read.IsError.Should().Be(!found);
        read.Summary.Should().Contain(found ? "/skills/cook/SKILL.md (lines 1-2 of 2)" : "outside every mount");
    }

    // ---- read ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_read_numbers_its_lines_under_a_heading_inside_the_quoting_and_names_the_offset_to_go_on_from()
    {
        var read = await Run("read", """{"path":"/conversation/attachments/server.log","offset":3,"limit":2}""", Attachments(File("server.log", Log)));

        read.IsError.Should().BeFalse();
        read.Summary.Should().Be(
            "/conversation/attachments/server.log (lines 3-4 of 30)\n<quoted source=\"/conversation/attachments/server.log\">\n"
            + "3: entry 03\n4: entry 04\n</quoted>\n[More lines: continue with offset=5]");
        read.Outcome.Should().Be("30 lines");
    }

    [Fact]
    public async Task A_negative_offset_reads_the_end_and_the_last_page_names_no_offset()
    {
        var read = await Run("read", """{"path":"/conversation/attachments/server.log","offset":-2}""", Attachments(File("server.log", Log)));

        read.Summary.Should().Be(
            "/conversation/attachments/server.log (lines 29-30 of 30)\n<quoted source=\"/conversation/attachments/server.log\">\n"
            + "29: entry 29\n30: entry 30\n</quoted>");
    }

    [Fact]
    public async Task A_page_holds_what_fits_its_characters_and_names_the_next_line()
    {
        var wide = string.Join('\n', Enumerable.Range(1, 40).Select(i => new string((char)('a' + i % 26), 1000)));

        var read = await Run("read", """{"path":"/conversation/attachments/wide.txt"}""", Attachments(File("wide.txt", wide)));

        read.Summary.Should().StartWith("/conversation/attachments/wide.txt (lines 1-14 of 40)")
            .And.EndWith("[More lines: continue with offset=15]");
        read.Summary.Length.Should().BeLessThan(FileShape.ResultChars, "the loop never cuts a page");
    }

    [Theory]
    [InlineData("""{"path":"/conversation/attachments/empty.txt"}""", "/conversation/attachments/empty.txt is empty.")]
    [InlineData("""{"path":"/conversation/attachments/server.log","offset":40}""", "/conversation/attachments/server.log has 30 lines; there is nothing from line 40 on.")]
    public async Task An_empty_file_and_an_offset_past_the_end_say_so(string arguments, string expected)
    {
        var read = await Run("read", arguments, Attachments(File("empty.txt", ""), File("server.log", Log)));

        read.Summary.Should().Be(expected);
    }

    [Fact]
    public async Task A_folder_lists_its_folders_first_then_its_files_with_their_sizes_in_counting_order()
    {
        var mount = Attachments(File("tc_10.txt", "x"), File("notes/a.md", "a"), File("tc_2.txt", new string('y', 2048)), File("big", ""));

        var read = await Run("read", """{"path":"/conversation/attachments"}""", mount);

        read.Summary.Should().Be("/conversation/attachments/\nnotes/\nbig  0 B\ntc_2.txt  2 KB\ntc_10.txt  1 B");
        read.Outcome.Should().Be("4 entries");
    }

    [Fact]
    public async Task The_root_lists_every_mount_with_what_it_holds()
    {
        var read = await Run("read", """{"path":"/"}""", Results(), Attachments(), new FakeMount());

        read.Summary.Should().Be(
            "/\n/conversation/attachments/  the files the person attached (read-only)\n"
            + $"/conversation/results/  {FileTools.ResultsAbout} (read-only)\n/servers/  every server's files");
    }

    [Fact]
    public async Task A_folder_above_mounts_lists_them_as_folders()
    {
        var read = await Run("read", """{"path":"/conversation/"}""", Results(), Attachments());

        read.Summary.Should().Be("/conversation/\nattachments/\nresults/");
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("/conversation/../../etc")]
    public async Task A_path_outside_every_mount_fails_naming_the_mounts(string path)
    {
        var read = await Run("read", $$"""{"path":"{{path}}"}""", Results(), Attachments());

        read.IsError.Should().BeTrue();
        read.Summary.Should().EndWith("is outside every mount. The files are under /conversation/attachments and /conversation/results; read / lists them.");
    }

    [Fact]
    public async Task A_path_that_does_not_exist_names_the_closest_ones_that_do()
    {
        var read = await Run("read", """{"path":"/conversation/results/tc_1"}""", Results());

        read.IsError.Should().BeTrue();
        read.Summary.Should().Be("/conversation/results/tc_1 does not exist. Closest paths that do: /conversation/results/tc_10, /conversation/results/tc_2.");
    }

    [Fact]
    public async Task A_file_that_is_not_text_is_refused_saying_what_it_is()
    {
        var read = await Run("read", """{"path":"/conversation/attachments/scan.pdf"}""",
            Attachments(new TextFile("scan.pdf", null, 900, NotText: "a scanned PDF with no text in it")));

        read.IsError.Should().BeTrue();
        read.Summary.Should().Be("/conversation/attachments/scan.pdf is a scanned PDF with no text in it, which read does not show.");
    }

    [Fact]
    public async Task A_picture_is_shown_for_the_turn_and_its_line_afterwards_names_how_to_see_it_again()
    {
        byte[] bytes = [1, 2, 3];
        var read = await Run("read", """{"path":"/conversation/attachments/cat.png"}""",
            Attachments(new TextFile("cat.png", null, 3, Picture: new LlmImage("image/png", bytes))));

        read.IsError.Should().BeFalse();
        read.Summary.Should().Be("/conversation/attachments/cat.png is a picture (image/png, 3 B), attached below for this turn.");
        var shown = read.Images.Should().ContainSingle().Subject;
        shown.Bytes.Should().Equal(bytes);
        shown.HiddenAs.Should().Be("[You looked at /conversation/attachments/cat.png here. It is no longer shown to you; read it again to see it.]");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2001)]
    public async Task A_limit_outside_one_to_the_most_lines_is_refused(int limit)
    {
        var read = await Run("read", $$"""{"path":"/conversation/results/tc_2","limit":{{limit}}}""", Results());

        read.Summary.Should().Be("limit is 1 to 2000 lines.");
    }

    [Fact]
    public async Task A_mounts_notes_are_printed_under_the_answer()
    {
        var read = await Run("read", """{"path":"/servers/ketchup/server.log"}""", new FakeMount());

        read.Summary.Should().EndWith("2: started\n</quoted>\nserver.log is the log of the run in progress.");
    }

    // ---- grep ---------------------------------------------------------------------------------

    [Fact]
    public async Task Grep_writes_grep_s_lines_with_whole_paths()
    {
        var grep = await Run("grep", """{"pattern":"entry 0[45]","path":"/conversation/attachments"}""", Attachments(File("server.log", Log)));

        grep.Summary.Should().Be(
            "grep in /conversation/attachments: 2 matching lines in 1 file.\n<quoted source=\"grep\">\n"
            + "/conversation/attachments/server.log:4:entry 04\n/conversation/attachments/server.log:5:entry 05\n</quoted>");
        grep.Outcome.Should().Be("2 matching lines");
    }

    [Fact]
    public async Task Grep_context_marks_its_lines_and_separates_groups_that_do_not_touch()
    {
        var grep = await Run("grep", """{"pattern":"entry (03|10)","path":"/conversation/attachments/server.log","context":1}""",
            Attachments(File("server.log", Log)));

        grep.Summary.Should().Contain(
            "/conversation/attachments/server.log-2-entry 02\n/conversation/attachments/server.log:3:entry 03\n"
            + "/conversation/attachments/server.log-4-entry 04\n--\n/conversation/attachments/server.log-9-entry 09\n"
            + "/conversation/attachments/server.log:10:entry 10\n/conversation/attachments/server.log-11-entry 11\n</quoted>");
    }

    [Fact]
    public async Task Grep_counts_and_lists_files()
    {
        var mount = Attachments(File("a.log", "x1\ny\nx2"), File("b.txt", "x3"), File("c.log", "none"));

        (await Run("grep", """{"pattern":"x","count":true}""", mount)).Summary
            .Should().Be("grep -c in /:\n/conversation/attachments/a.log:2\n/conversation/attachments/b.txt:1");
        (await Run("grep", """{"pattern":"X","ignore_case":true,"files_with_matches":true,"include":"*.log"}""", mount)).Summary
            .Should().Be("grep -l in /:\n/conversation/attachments/a.log");
    }

    [Fact]
    public async Task Grep_stops_at_its_most_matching_lines_and_says_more_match()
    {
        var many = string.Join('\n', Enumerable.Range(1, 300).Select(i => $"hit {i}"));

        var grep = await Run("grep", """{"pattern":"hit"}""", Attachments(File("many.txt", many)));

        grep.Summary.Should().StartWith("grep in /: 200 matching lines in 1 file.")
            .And.EndWith("Stopped at 200 matching lines; more match. Narrow the pattern or the path.");
    }

    [Fact]
    public async Task Grep_over_the_root_searches_every_mount_and_skips_what_is_not_text_saying_so()
    {
        var grep = await Run("grep", """{"pattern":"^first$|entry 01$"}""",
            Skills(), Attachments(File("server.log", Log), new TextFile("cat.png", null, 10, NotText: "a picture")));

        grep.Summary.Should().Contain("/conversation/attachments/server.log:1:entry 01\n/skills/cook/SKILL.md:1:first")
            .And.EndWith("Not searched, not text: /conversation/attachments/cat.png.");
    }

    [Theory]
    [InlineData("""{"pattern":"alpha"}""", false)]
    [InlineData("""{"pattern":"alpha","path":"/"}""", false)]
    [InlineData("""{"pattern":"alpha","path":"/conversation"}""", true)]
    [InlineData("""{"pattern":"alpha","path":"/conversation/results"}""", true)]
    public async Task The_conversations_results_are_searched_only_by_a_path_that_reaches_them(string arguments, bool found)
    {
        (await Run("grep", arguments, Results(), Attachments(File("a.log", "x")))).Summary.Contains("tc_10:2:alpha", StringComparison.Ordinal).Should().Be(found);
    }

    [Fact]
    public async Task Grep_that_reaches_its_most_names_the_mounts_it_did_not_come_to()
    {
        var many = string.Join('\n', Enumerable.Repeat("first", 200));

        var grep = await Run("grep", """{"pattern":"first"}""", Skills(), Attachments(File("many.txt", many)));

        grep.Summary.Should().EndWith("Stopped at the most one search answers; not searched: /skills.");
    }

    [Fact]
    public async Task Grep_shows_the_part_of_a_very_long_line_around_its_match()
    {
        var line = new string('x', 40_000) + "NEEDLE" + new string('y', 40_000);

        var grep = await Run("grep", """{"pattern":"needle"}""", Attachments(File("one.json", line)));

        grep.Summary.Should().Contain("xNEEDLEy").And.Contain("[cut from a line of 80006 characters]").And.NotContain("did not fit");
        grep.Summary.Length.Should().BeLessThan(FileShape.GrepLineChars + 300);
    }

    [Fact]
    public async Task Read_says_a_line_longer_than_a_page_is_cut()
    {
        var read = await Run("read", """{"path":"/conversation/attachments/one.json"}""", Attachments(File("one.json", new string('x', 40_000))));

        read.Summary.Should().EndWith("[Line 1 is cut: its first 15000 of 40000 characters are shown. grep shows the part around a match.]");
    }

    [Theory]
    [InlineData("""{"pattern":"("}""", "The pattern is a regular expression, as grep -E takes it, never a glob:")]
    [InlineData("""{"pattern":"*.md"}""", "The pattern is a regular expression, as grep -E takes it, never a glob:")]
    [InlineData("""{"pattern":"**/*.md"}""", "The pattern is a regular expression, as grep -E takes it, never a glob:")]
    [InlineData("""{"pattern":"x","context":51}""", "context is 0 to 50.")]
    public async Task Grep_refuses_a_pattern_it_cannot_read_and_options_out_of_bounds(string arguments, string refusal)
    {
        var grep = await Run("grep", arguments, Results());

        grep.IsError.Should().BeTrue();
        grep.Summary.Should().StartWith(refusal);
    }

    [Fact]
    public async Task Grep_ignores_case_unless_asked_not_to()
    {
        var mount = Attachments(File("armor.md", "| Chain mail | 75 gp |\n| chain shirt | 50 gp |\n| Longbow | 50 gp |"));

        (await Run("grep", """{"pattern":"chain|longbow"}""", mount)).Summary
            .Should().Be("grep in /: 3 matching lines in 1 file.\n<quoted source=\"grep\">\n/conversation/attachments/armor.md:1:| Chain mail | 75 gp |\n"
                + "/conversation/attachments/armor.md:2:| chain shirt | 50 gp |\n/conversation/attachments/armor.md:3:| Longbow | 50 gp |\n</quoted>");
        (await Run("grep", """{"pattern":"chain|longbow","ignore_case":false}""", mount)).Summary
            .Should().Be("grep in /: 1 matching line in 1 file.\n<quoted source=\"grep\">\n/conversation/attachments/armor.md:2:| chain shirt | 50 gp |\n</quoted>");
    }

    [Fact]
    public void The_grep_tool_says_it_ignores_case_and_takes_a_regular_expression_never_a_glob()
    {
        var grep = FileTools.Definitions(["/conversation/attachments"], []).Single(t => t.Name == FileTools.Grep);

        grep.Description.Should().StartWith("grep -rniE over the files");
        grep.Parameters.Single(p => p.Name == "pattern").Description.Should().Contain("never a glob");
        grep.Parameters.Single(p => p.Name == "ignore_case").Description.Should().Be("-i, on unless false: false matches case exactly.");
    }

    [Fact]
    public async Task Grep_with_no_match_says_so()
    {
        (await Run("grep", """{"pattern":"zzz"}""", Results())).Summary.Should().Be("grep in /: no line matches.");
        (await Run("grep", """{"pattern":"two","include":"*.ini"}""", Results())).Summary.Should().Be("grep in /: no line matches in the files named *.ini.");
    }

    // ---- glob ---------------------------------------------------------------------------------

    [Fact]
    public async Task Glob_without_a_slash_matches_names_in_any_folder_newest_first_with_labels()
    {
        var glob = await Run("glob", """{"pattern":"tc_*"}""", Results());

        glob.Summary.Should().Be("/conversation/results/tc_10 (webfetch)\n/conversation/results/tc_2 (list_servers)");
        glob.Outcome.Should().Be("2 files");
    }

    [Theory]
    [InlineData("""{"pattern":"notes/*.md","path":"/conversation/attachments"}""")]
    [InlineData("""{"pattern":"/conversation/attachments/notes/*.md"}""")]
    [InlineData("""{"pattern":"conversation/attachments/**/*.md"}""")]
    [InlineData("""{"pattern":"**/*.md"}""")]
    public async Task Glob_with_a_slash_matches_paths_from_the_folder_searched(string arguments)
    {
        var glob = await Run("glob", arguments, Results(), Attachments(File("notes/a.md", "a"), File("b.md", "b")));

        glob.Summary.Split('\n').Should().Contain("/conversation/attachments/notes/a.md");
    }

    [Fact]
    public async Task Glob_from_the_root_matches_a_pattern_with_folders_in_any_mount()
    {
        (await Run("glob", """{"pattern":"notes/*.md"}""", Skills(), Attachments(File("trip/notes/a.md", "a")))).Summary
            .Should().Be("/conversation/attachments/trip/notes/a.md");
    }

    [Theory]
    [InlineData("""{"pattern":"*.ini"}""", "No files found under /conversation/attachments and /skills.")]
    [InlineData("""{"pattern":"notes/*.md","path":"/conversation/attachments"}""",
        "No files found under /conversation/attachments.\nThe pattern was matched from that folder; \"**/notes/*.md\" matches in any folder under it.")]
    public async Task Glob_that_finds_nothing_says_where_it_looked(string arguments, string expected)
    {
        (await Run("glob", arguments, Skills(), Attachments(File("trip/notes/a.md", "a")))).Summary.Should().Be(expected);
    }

    [Fact]
    public async Task Glob_lists_its_most_paths_and_says_more_match()
    {
        var files = Enumerable.Range(1, 250).Select(i => File($"f{i}.txt", "")).ToArray();

        var glob = await Run("glob", """{"pattern":"*.txt"}""", Attachments(files));

        glob.Summary.Split('\n').Should().HaveCount(201);
        glob.Summary.Should().EndWith("More files match than are listed: narrow the pattern or the path.");
    }

    // ---- write and edit -----------------------------------------------------------------------

    [Fact]
    public async Task A_change_to_a_read_only_mount_is_refused_naming_the_mounts_that_take_one()
    {
        var edit = await Run("edit", """{"path":"/conversation/results/tc_2","old_string":"two","new_string":"2"}""", Results(), new FakeMount());

        edit.IsError.Should().BeTrue();
        edit.Summary.Should().Be(
            $"/conversation/results/tc_2 is read-only: /conversation/results holds {FileTools.ResultsAbout}. edit changes files under /servers.");
    }

    [Fact]
    public async Task An_edit_hands_its_mount_the_ask_with_the_diff_the_version_read_and_the_text_to_undo_to()
    {
        var mount = new FakeMount();

        var edit = await Run("edit", """{"path":"/servers/ketchup/server.ini","old_string":"Port=1","new_string":"Port=2"}""", mount);

        edit.IsError.Should().BeFalse();
        edit.Summary.Should().Be("Edited /servers/ketchup/server.ini (1 replacement).");
        var write = mount.Written.Should().ContainSingle().Subject;
        (write.Tool, write.Inside, write.Content, write.Before, write.Version).Should()
            .Be(("edit", "ketchup/server.ini", "Name=a\nPort=2\n", "Name=a\nPort=1\n", "v1"));
        write.Ask.Should().Be(new FileAsk(
            "edit", "/servers/ketchup/server.ini", "Edit /servers/ketchup/server.ini",
            "In /servers/ketchup/server.ini, replace \"Port=1\" with \"Port=2\".",
            new ChangeEdit("/servers/ketchup/server.ini", "Name=a\nPort=1\n", "Name=a\nPort=2\n")));
        edit.Pending!.IsChange.Should().BeTrue();
        (edit.Pending.Verb, edit.Pending.Subject, edit.Pending.Summary).Should()
            .Be(("edit", "/servers/ketchup/server.ini", "Edited /servers/ketchup/server.ini (1 replacement)."));
        JsonSerializer.Deserialize(edit.Pending.Payload!.Value, TestJson.Default.FakeUndo).Should().Be(new FakeUndo("ketchup/server.ini", "Name=a\nPort=1\n"));
        edit.Pending.Edits.Should().ContainSingle();
    }

    [Theory]
    [InlineData("""{"path":"/servers/ketchup/server.ini","old_string":"=","new_string":":"}""",
        "old_string appears 2 times in /servers/ketchup/server.ini, so which one was meant is unknown. Include a surrounding line to make it unique, or set replace_all to replace every one.")]
    [InlineData("""{"path":"/servers/ketchup/server.ini","old_string":"Port=9","new_string":"x"}""",
        "old_string is not in /servers/ketchup/server.ini. Read the file and copy the text exactly, without the line numbers.")]
    [InlineData("""{"path":"/servers/ketchup/server.ini","old_string":"","new_string":"x"}""",
        "old_string is empty. Give the text to replace; write replaces a whole file.")]
    [InlineData("""{"path":"/servers/ketchup/server.ini","old_string":"Port","new_string":"Port"}""",
        "new_string is the same as old_string, so the edit changes nothing.")]
    [InlineData("""{"path":"/servers/ketchup/new.ini","old_string":"a","new_string":"b"}""",
        "/servers/ketchup/new.ini does not exist, so it has none of that text; write makes a file.")]
    public async Task An_edit_that_cannot_be_made_says_why_and_writes_nothing(string arguments, string refusal)
    {
        var mount = new FakeMount();

        var edit = await Run("edit", arguments, mount);

        edit.IsError.Should().BeTrue();
        edit.Summary.Should().Be(refusal);
        mount.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_all_replaces_every_place_and_counts_them()
    {
        var mount = new FakeMount();

        var edit = await Run("edit", """{"path":"/servers/ketchup/server.ini","old_string":"=","new_string":": ","replace_all":true}""", mount);

        edit.Summary.Should().Be("Edited /servers/ketchup/server.ini (2 replacements).");
        mount.Written.Single().Content.Should().Be("Name: a\nPort: 1\n");
    }

    [Fact]
    public async Task An_edit_matches_a_file_with_windows_line_ends_and_keeps_them()
    {
        var mount = new FakeMount();
        mount.Files["ketchup/server.ini"] = ("Name=a\r\nPort=1\r\n", "v1");

        await Run("edit", """{"path":"/servers/ketchup/server.ini","old_string":"Name=a\nPort=1","new_string":"Name=b\nPort=1"}""", mount);

        mount.Written.Single().Content.Should().Be("Name=b\r\nPort=1\r\n");
    }

    [Fact]
    public async Task A_file_that_changed_since_it_was_read_is_not_written_and_the_model_reads_why()
    {
        var mount = new FakeMount { Conflict = true };

        var edit = await Run("edit", """{"path":"/servers/ketchup/server.ini","old_string":"Port=1","new_string":"Port=2"}""", mount);

        edit.IsError.Should().BeTrue();
        edit.Summary.Should().Be("/servers/ketchup/server.ini changed since it was read, so nothing was written. Read it again and redo the edit.");
        edit.Pending.Should().BeNull();
    }

    [Fact]
    public async Task A_write_makes_a_file_that_does_not_exist_and_replaces_one_that_does()
    {
        var mount = new FakeMount();

        var made = await Run("write", """{"path":"/servers/ketchup/motd.txt","content":"hi\nthere\n"}""", mount);
        var replaced = await Run("write", """{"path":"/servers/ketchup/server.ini","content":"Name=b\n"}""", mount);

        made.Summary.Should().Be("Wrote /servers/ketchup/motd.txt (2 lines).");
        mount.Written[0].Ask.Summary.Should().Be("Make /servers/ketchup/motd.txt, 2 lines.");
        mount.Written[0].Version.Should().BeNull();
        replaced.Summary.Should().Be("Wrote /servers/ketchup/server.ini (1 line).");
        mount.Written[1].Ask.Should().Match<FileAsk>(a => a.Title == "Write /servers/ketchup/server.ini"
            && a.Summary == "Replace the whole of /servers/ketchup/server.ini: 2 lines before, 1 line after.");
    }

    [Fact]
    public async Task A_write_of_what_the_file_holds_changes_nothing_and_says_so()
    {
        var write = await Run("write", """{"path":"/servers/ketchup/server.ini","content":"Name=a\nPort=1\n"}""", new FakeMount());

        write.Summary.Should().Be("/servers/ketchup/server.ini already holds that content, so the write changes nothing.");
    }

    [Fact]
    public async Task A_refusal_of_the_mount_is_passed_on_in_its_own_words()
    {
        var write = await Run("write", """{"path":"/servers/ketchup/locked.ini","content":"x"}""", new FakeMount());

        write.IsError.Should().BeTrue();
        write.Summary.Should().Be("locked.ini is kept by the game.");
    }

    [Fact]
    public async Task A_read_of_a_document_says_how_many_of_its_pages_it_gave()
    {
        var whole = await Run("read", """{"path":"/phone/policy.pdf"}""", new DocumentMount());
        var middle = await Run("read", """{"path":"/phone/policy.pdf","offset":7,"limit":4}""", new DocumentMount());

        whole.Outcome.Should().Be("PDF, 3 pages");
        middle.Summary.Should().Contain("7: Glass").And.Contain("10: --- Page 3 ---");
        middle.Outcome.Should().Be("PDF, 2 pages");
    }

    [Fact]
    public void A_page_line_names_a_page_by_its_number()
    {
        DocumentText.IsPageLine(DocumentText.PageLine(12)).Should().BeTrue();
        DocumentText.IsPageLine("--- Page ---").Should().BeFalse();
        DocumentText.IsPageLine("--- Page two ---").Should().BeFalse();
        DocumentText.IsPageLine("Page 2").Should().BeFalse();
    }

    // ---- the offer ----------------------------------------------------------------------------

    [Fact]
    public void The_tools_name_their_mounts_and_write_and_edit_come_only_with_a_writable_one()
    {
        FileTools.Definitions(["/conversation/attachments", "/conversation/results"], []).Select(t => t.Name)
            .Should().Equal("read", "grep", "glob");
        var tools = FileTools.Definitions(["/conversation/attachments", "/conversation/results", "/servers"], ["/servers"]);
        tools.Select(t => t.Name).Should().Equal("read", "write", "edit", "grep", "glob");
        tools[0].Description.Should().StartWith("Read a file, or list a folder. The files are under /conversation/attachments, /conversation/results and /servers;");
        tools[2].Description.Should().Contain("Files under /servers can be changed");
    }

    /// <summary>A mount at <c>/phone</c> whose one file is a document of three pages, read as its text.</summary>
    private sealed class DocumentMount : IFileMount
    {
        private static readonly string Text = DocumentText.Join(["Policy\nHolder: A. Person", "Section 4\nGlass\ncover", "Claims"]);

        public string Path => "/phone";

        public string About => "the phone's files";

        public bool Writable => false;

        public Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(FileView.Window(Text, offset, limit) with { Document = true }));

        public Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new GlobFound([])));

        public Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new GrepFound([])));

        public Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<FileContent>("not here"));

        public Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<FileWritten>("not here"));
    }

    /// <summary>A writable mount at <c>/servers</c> over a dictionary, with a version per file, that records what it is asked to write.</summary>
    private sealed class FakeMount : IFileMount
    {
        public Dictionary<string, (string Text, string Version)> Files { get; } = new(StringComparer.Ordinal)
        {
            ["ketchup/server.ini"] = ("Name=a\nPort=1\n", "v1"),
            ["ketchup/server.log"] = ("starting\nstarted", "v1"),
        };

        public List<FileWrite> Written { get; } = [];

        public bool Conflict { get; init; }

        public string Path => "/servers";

        public string About => "every server's files";

        public bool Writable => true;

        public Task<Result<FileView>> ReadAsync(string inside, int offset, int limit, CancellationToken cancellationToken)
        {
            var lines = FileShape.SplitLines(Files[inside].Text);
            return Task.FromResult(Result.Success(new FileView
            {
                TotalLines = lines.Count,
                Lines = [.. lines.Select((l, i) => new NumberedLine(i + 1, l))],
                Notes = ["server.log is the log of the run in progress."],
            }));
        }

        public Task<Result<GlobFound>> GlobAsync(string pattern, string inside, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new GlobFound([])));

        public Task<Result<GrepFound>> GrepAsync(GrepQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success(new GrepFound([])));

        public Task<Result<FileContent>> ContentAsync(string inside, CancellationToken cancellationToken) =>
            Task.FromResult(inside.EndsWith("locked.ini", StringComparison.Ordinal)
                ? Result.Failure<FileContent>("locked.ini is kept by the game.")
                : Files.TryGetValue(inside, out var file)
                    ? Result.Success(new FileContent(file.Text, file.Version))
                    : Result.Success(new FileContent("", null, Exists: false)));

        public Task<Result<FileWritten>> WriteAsync(FileWrite write, CancellationToken cancellationToken)
        {
            if (Conflict)
                return Task.FromResult(Result.Success(new FileWritten(null, Conflict: true)));

            Written.Add(write);
            return Task.FromResult(Result.Success(new FileWritten(
                JsonSerializer.SerializeToElement(new FakeUndo(write.Inside, write.Before), TestJson.Default.FakeUndo))));
        }
    }
}

/// <summary>The undo the fake mount answers: the file and the text it held.</summary>
internal sealed record FakeUndo(string Path, string Content);

[System.Text.Json.Serialization.JsonSerializable(typeof(FakeUndo))]
internal sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;
