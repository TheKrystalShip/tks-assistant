using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Search;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Which values of a project's <c>.env</c> files are hidden: in each way a file may hold one and a program may print it, and not
/// where the value is plainly no secret. Every value here is invented.
/// </summary>
public class SecretValueTests
{
    private const string Value = "zq81abcdef99";

    private static string Folder(string name, params (string Path, string Text)[] files)
    {
        var root = Path.Combine(Directory.CreateTempSubdirectory("secret-values-").FullName, name);
        Directory.CreateDirectory(root);
        foreach (var (path, text) in files)
            File.WriteAllText(Path.Combine(root, path), text);
        return root;
    }

    private static ShellSecrets Secrets(string project) => new(
        Options.Create(new HarnessOptions { Shell = new ShellOptions { Enabled = true, Directory = project } }),
        Options.Create(new LlamaCppOptions()), Options.Create(new WebSearchOptions()), [], NullLogger<ShellSecrets>.Instance);

    // A text as it is shown where the project's file holds this.
    private static string Shown(string env, string text) => Secrets(Folder("shop", (".env", env))).Refresh().Hide(text);

    // ---- how a file holds one, and how a program prints it ------------------------------------

    [Theory]
    [InlineData($"KEY={Value}\t# the key\n")]
    [InlineData($"KEY={Value};\n")]
    [InlineData($"export KEY={Value}; export B=1\n")]
    [InlineData($"export B=1; export KEY={Value}\n")]
    [InlineData($"export B=1 KEY={Value}\n")]
    [InlineData($"export KEY={Value} B\n")]
    [InlineData($"B=\"1\"; KEY={Value}\n")]
    [InlineData($"B=1; KEY={Value}\n")]
    [InlineData($"KEY=\"  {Value}  \"\n")]
    [InlineData($"KEY=\"{Value}\n")]
    [InlineData($"KEY={Value}#1\n")]
    [InlineData($"  KEY = {Value}  \r\n")]
    [InlineData($"key={Value}\n")]
    [InlineData($"#KEY={Value};\n")]
    public void A_value_is_hidden_when_the_file_is_printed_and_when_a_program_prints_it_alone(string env)
    {
        Shown(env, env).Should().NotContain(Value);
        Shown(env, $"the key is {Value}.").Should().MatchRegex(@"^the key is \[secret (KEY|key)\]\.$");
    }

    private const string First = "MIIzq81abcdefzq81abcdef";
    private const string Second = "QQzq81abcdefzq81";

    [Theory]
    [InlineData($"KEY=-----BEGIN PRIVATE KEY-----\\n{First}\\n{Second}\\n-----END PRIVATE KEY-----\\n\n")]
    [InlineData($"KEY='-----BEGIN PRIVATE KEY-----\\n{First}\\n{Second}\\n-----END PRIVATE KEY-----\\n'\n")]
    [InlineData($"KEY=\"-----BEGIN PRIVATE KEY-----\\n{First}\\n{Second}\\n-----END PRIVATE KEY-----\\n\"\n")]
    [InlineData($"KEY=\"-----BEGIN PRIVATE KEY-----\n{First}\n{Second}\n-----END PRIVATE KEY-----\"\n")]
    [InlineData($"KEY=\"-----BEGIN PRIVATE KEY----- {First} {Second} -----END PRIVATE KEY-----\"\n")]
    [InlineData($"KEY=-----BEGIN PRIVATE KEY-----\\\\n{First}\\\\n{Second}\\\\n-----END PRIVATE KEY-----\n")]
    [InlineData($"KEY=-----BEGIN PRIVATE KEY-----{First}{Second}-----END PRIVATE KEY-----\n")]
    public void A_private_key_is_hidden_on_one_line_and_on_its_own_lines(string env)
    {
        Shown(env, env).Should().NotContain("zq81");
        if (!env.Contains(First + Second, StringComparison.Ordinal))
            Shown(env, $"-----BEGIN PRIVATE KEY-----\n{First}\n{Second}\n-----END PRIVATE KEY-----\n")
                .Should().Be("-----BEGIN PRIVATE KEY-----\n[secret KEY]\n[secret KEY]\n-----END PRIVATE KEY-----\n");
    }

    [Theory]
    [InlineData($"postgres://app:{Value}@db:5432/app", $"postgresql+asyncpg://app:{Value}@db:5432/app", "postgresql+asyncpg://app:[secret STORE.password]@db:5432/app")]
    [InlineData($"redis://:{Value}@cache", $"AUTH {Value}", "AUTH [secret STORE.password]")]
    [InlineData("postgres://app:zq81%2Fabc%40def@db/app", "password zq81/abc@def, or zq81%2Fabc%40def", "password [secret STORE.password], or [secret STORE.password]")]
    [InlineData("postgres://app:zq81/abc@def@db/app", "zq81/abc", "[secret STORE.password]")]
    [InlineData($"app:{Value}@tcp(db:3306)/app", Value, "[secret STORE.password]")]
    [InlineData($"Server=db;User Id=app;Password={Value};", Value, "[secret STORE.password]")]
    [InlineData($"host=db password={Value} dbname=app", Value, "[secret STORE.password]")]
    [InlineData($"https://x.test/in?user=app&password={Value}", Value, "[secret STORE.password]")]
    [InlineData("postgres://app:short@db/app", "short", "short")]
    [InlineData("postgres://postgres:password@db/app", "type the password", "type the password")]
    [InlineData("https://x.test:12345678/a@b", "12345678", "12345678")]
    [InlineData("nginx:1.25.3-alpine@sha256:0011223344", "1.25.3-alpine", "1.25.3-alpine")]
    public void The_password_inside_a_value_is_a_value_of_its_own(string value, string text, string shown)
    {
        Shown($"STORE={value}\n", text).Should().Be(shown);
        Shown($"STORE={value}\n", $"it is {value}").Should().StartWith("it is [secret STORE]");
    }

    [Fact]
    public void A_password_the_project_is_named_by_is_none()
    {
        Shown("STORE=postgres://app:my-shop-site@db/app\n", "in my-shop-site").Should().Be("in [secret STORE.password]");
        Secrets(Folder("my-shop-site", (".env", "STORE=postgres://app:my-shop-site@db/app\n"))).Refresh().Hide("in my-shop-site").Should().Be("in my-shop-site");
    }

    // ---- what is plainly no secret ------------------------------------------------------------

    [Fact]
    public void A_value_is_shown_where_its_variable_plainly_names_no_secret()
    {
        PlainValues.Names.Should().BeEquivalentTo("REGION", "TZ", "TIMEZONE", "LOCALE", "LANG", "PORT", "HOST", "ENV", "LEVEL", "NAME");
        foreach (var name in PlainValues.Names.SelectMany(n => new[] { n, n.ToLowerInvariant(), "APP_" + n, "app" + n[0] + n[1..].ToLowerInvariant(), "App__" + n }))
            Shown($"{name}={Value}\n", $"it is {Value}").Should().Be($"it is {Value}", name);
    }

    [Theory]
    [InlineData("KEY_NAME")]
    [InlineData("SECRET_REGION")]
    [InlineData("TOKEN_ENV")]
    [InlineData("dbPasswordName")]
    [InlineData("ADMIN_PASS_NAME")]
    [InlineData("AUTH_HOST")]
    [InlineData("CREDENTIALS_NAME")]
    [InlineData("PRIVATE_HOST")]
    [InlineData("APIKEY_NAME")]
    [InlineData("NAME_OF_IT")]
    [InlineData("HOSTNAME")]
    [InlineData("USERNAME")]
    [InlineData("TITLE")]
    public void And_hidden_where_another_word_of_it_names_one_or_its_last_word_is_another(string name) =>
        Shown($"{name}={Value}\n", $"it is {Value}").Should().Be($"it is [secret {name}]");

    [Fact]
    public void A_plain_name_shows_no_address_that_holds_a_password() =>
        Shown($"DB_HOST=postgres://app:{Value}@db/app\n", $"postgres://app:{Value}@db/app and {Value}").Should().Be("[secret DB_HOST] and [secret DB_HOST.password]");

    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://localhost:5173/", true)]
    [InlineData("https://shop.localhost/api", true)]
    [InlineData("localhost:5432", true)]
    [InlineData("127.0.0.1:8080", true)]
    [InlineData("ws://[::1]:3000/live", true)]
    [InlineData("http://0.0.0.0:3000", true)]
    [InlineData("http://localhost:3000,http://localhost:5173", true)]
    [InlineData("http://localhost:3000,https://x.test/in", false)]
    [InlineData($"http://app:{Value}@localhost:5173", false)]
    [InlineData("http://app@localhost:5173", false)]
    [InlineData($"http://localhost:5173/?key={Value}", false)]
    [InlineData($"http://localhost:5173/#{Value}", false)]
    [InlineData("http://localhost.x.test/in", false)]
    [InlineData("http://x.test/localhost", false)]
    public void An_address_of_this_machine_is_shown_unless_it_holds_a_user_or_a_query(string address, bool shown) =>
        Shown($"SITE_URL={address}\n", $"at {address} now").Should().Be(shown ? $"at {address} now" : "at [secret SITE_URL] now");

    [Fact]
    public void The_name_of_a_folder_the_project_lies_in_is_shown_there_and_hidden_in_another_project()
    {
        const string env = "STORE=invoices-shop\nLONGER=invoices-shop-2\n";
        const string text = "/home/ana/invoices-shop/src and invoices-shop-2";

        Secrets(Folder("invoices-shop", (".env", env))).Refresh().Hide(text).Should().Be("/home/ana/invoices-shop/src and [secret LONGER]");
        Secrets(Folder("other", (".env", env))).Refresh().Hide(text).Should().Be("/home/ana/[secret STORE]/src and [secret LONGER]");
        var above = Path.Combine(Folder("invoices-shop"), "web");
        Directory.CreateDirectory(above);
        File.WriteAllText(Path.Combine(above, ".env"), env);
        Secrets(above).Refresh().Hide(text).Should().Be("/home/ana/invoices-shop/src and [secret LONGER]", "a folder above it is in every path too");
    }

    [Fact]
    public void A_value_that_was_hidden_stays_hidden_under_a_plainer_name_and_after_its_file_is_renamed()
    {
        var project = Folder("shop", (".env", $"API_TOKEN={Value}\n"));
        var secrets = Secrets(project);
        secrets.Refresh().Hide(Value).Should().Be("[secret API_TOKEN]");

        File.WriteAllText(Path.Combine(project, ".env"), $"APP_NAME={Value}\n");
        secrets.Refresh().Hide(Value).Should().Be("[secret API_TOKEN]");
        File.Move(Path.Combine(project, ".env"), Path.Combine(project, "settings.txt"));
        secrets.Refresh().Hide(Value).Should().Be("[secret API_TOKEN]");
    }

    // ---- when it is read ----------------------------------------------------------------------

    [Fact]
    public void A_file_is_read_again_though_its_time_and_its_length_say_nothing_changed()
    {
        var shared = Path.Combine(Folder("shared", ("shared.env", "KEY=first-zq81abcdef\n")), "shared.env");
        var project = Folder("shop");
        File.CreateSymbolicLink(Path.Combine(project, ".env"), shared);
        var secrets = Secrets(project);
        secrets.Refresh().Hide("first-zq81abcdef").Should().Be("[secret KEY]");

        var time = File.GetLastWriteTimeUtc(shared);
        File.WriteAllText(shared, "KEY=other-zq99fedcba\n");
        File.SetLastWriteTimeUtc(shared, time);
        secrets.Refresh().Hide("other-zq99fedcba").Should().Be("[secret KEY]");
        File.WriteAllText(shared, "KEY=a-much-longer-zq99fedcba\n");
        secrets.Refresh().Hide("a-much-longer-zq99fedcba").Should().Be("[secret KEY]");
    }

    [Fact]
    public void A_link_to_what_has_no_end_is_left_alone()
    {
        var project = Folder("shop", ("web.env", $"KEY={Value}\n"));
        File.CreateSymbolicLink(Path.Combine(project, ".env"), "/dev/zero");

        Secrets(project).Refresh().Hide(Value).Should().Be("[secret KEY]");
    }

    [Fact]
    public void A_mark_in_a_value_s_place_is_no_value_and_is_told_of()
    {
        var project = Folder("shop", (".env", $"KEY={Value}\n"));
        var secrets = Secrets(project);
        secrets.Refresh();
        secrets.Marked.Should().BeEmpty();

        File.WriteAllText(Path.Combine(project, ".env"), $"OTHER=[secret KEY]\nKEY={Value}\n");

        secrets.Refresh().Hide($"{Value} [secret KEY]").Should().Be("[secret KEY] [secret KEY]");
        secrets.Marked.Should().Equal((Path.Combine(project, ".env"), "OTHER"));
        secrets.VariablesFor("echo $OTHER $KEY", project).Should().ContainSingle().Which.Value.Should().Be(Value);
    }

    // ---- a mark in a call ---------------------------------------------------------------------

    private static string? Refusal(ShellSecrets secrets, string command) =>
        secrets.RefusalFor(LlmToolCall.Create(new Tool("shell"), new Dictionary<string, string?> { ["command"] = command }))?.Summary;

    [Theory]
    [InlineData("api_token")]
    [InlineData("Api__Token")]
    [InlineData("app.token")]
    [InlineData("APP-TOKEN")]
    public void The_mark_of_a_name_in_any_letters_is_refused(string name)
    {
        var secrets = Secrets(Folder("shop", (".env", $"{name}={Value}\nPORT=1\n")));
        secrets.Refresh().Hide($"{name}={Value}").Should().Be($"{name}=[secret {name}]");

        Refusal(secrets, $"echo '{name}=[secret {name}]' > .env").Should().NotBeNull()
            .And.Match(text => name.Contains('_', StringComparison.Ordinal) ? text.Contains($"Write \"${name}\" in its place") : !text.Contains('$'), "bash knows no variable with a dot or a hyphen in its name");
    }

    [Fact]
    public void The_password_inside_an_address_is_had_with_the_address()
    {
        var secrets = Secrets(Folder("shop", (".env", $"STORE_URL=postgres://app:{Value}@db/app\n")));

        Refusal(secrets, "psql postgres://app:[secret STORE_URL.password]@db/app").Should()
            .Contain("[secret STORE_URL.password] is the password inside the value of STORE_URL, so use that value whole.").And.Contain("Write \"$STORE_URL\" in its place");
    }
}
