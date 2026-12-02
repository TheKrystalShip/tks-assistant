using System.Text.Json;

using TheKrystalShip.Assistant.Suite.Hosting;
using TheKrystalShip.Assistant.Suite.Json;

namespace TheKrystalShip.Assistant.Suite.Tests;

public sealed class JsonTests
{
    private static bool Holds(string actual, string expected) => JsonLeaves.Contains(JsonLeaves.Of(actual), JsonLeaves.Of(expected));

    [Fact]
    public void A_raw_value_is_copied_whole_and_written_back_as_it_was()
    {
        var spec = Recorded.Case("""
            { "turns": [ { "say": "x" } ],
              "expect": { "calls": [ { "tool": "t", "arguments": { "a": [1, 2.5e3, "x\"y", null, true], "b": { "c": {} }, "d": false } } ] } }
            """);

        var raw = spec.Expect.Calls.Single().Arguments!.Value;

        raw.Text.Should().StartWith("""{"a":[1,2.5e3,""").And.EndWith(""",null,true],"b":{"c":{}},"d":false}""");
        JsonLeaves.Of(raw.Text).Should().HaveCount(6).And.Contain(new JsonLeaf("a[]", true, "x\"y"));
    }

    [Fact]
    public void Leaves_name_each_scalar_by_its_path()
    {
        JsonLeaves.Of("""{"server":"Ketchup","limits":{"players":8},"tags":["a","b"],"items":[{"name":"n"}]}""").Should().Equal(
            new JsonLeaf("server", true, "Ketchup"),
            new JsonLeaf("limits.players", false, "8"),
            new JsonLeaf("tags[]", true, "a"),
            new JsonLeaf("tags[]", true, "b"),
            new JsonLeaf("items[].name", true, "n"));
    }

    [Fact]
    public void Blank_text_and_empty_containers_have_no_leaves() =>
        (JsonLeaves.Of("").Count + JsonLeaves.Of("{}").Count + JsonLeaves.Of("[]").Count).Should().Be(0);

    [Fact]
    public void Text_that_is_not_json_is_refused()
    {
        var read = () => JsonLeaves.Of("{\"a\":");

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("""{"server":"Ketchup","deep":true}""", """{"server":"ketchup"}""", true)]
    [InlineData("""{"server":"Ketchup"}""", """{"server":"Ketchup","deep":true}""", false)]
    [InlineData("""{"server":"Ketchup"}""", """{"server":"Valheim"}""", false)]
    [InlineData("""{"path":"config/serverconfig.txt"}""", """{"path":"~serverconfig\\.txt$"}""", true)]
    [InlineData("""{"path":"config/serverconfig.ini"}""", """{"path":"~serverconfig\\.txt$"}""", false)]
    [InlineData("""{"limit":5}""", """{"limit":5}""", true)]
    [InlineData("""{"limit":5}""", """{"limit":"5"}""", true)]
    [InlineData("""{"filter":{"name":"a","on":true}}""", """{"filter":{"on":true}}""", true)]
    [InlineData("""{"ids":["a","b","c"]}""", """{"ids":["c","a"]}""", true)]
    [InlineData("""{"ids":["a","b"]}""", """{"ids":["d"]}""", false)]
    [InlineData("""{"anything":1}""", """{}""", true)]
    [InlineData("""{"note":null}""", """{"note":null}""", true)]
    public void Expected_arguments_are_a_subset_of_the_calls(string actual, string expected, bool holds) =>
        Holds(actual, expected).Should().Be(holds);

    [Fact]
    public void The_subject_of_a_token_is_read_from_its_payload()
    {
        var payload = Convert.ToBase64String("""{"sub":"una","aud":"kgsm"}"""u8.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        FakeIdentity.SubjectOf($"header.{payload}.signature").Should().Be("una");
        FakeIdentity.SubjectOf("not-a-token").Should().BeNull();
        FakeIdentity.SubjectOf("a.!!!.c").Should().BeNull();
    }
}
