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
        const string value = "shop-4 (new)";
        foreach (var name in PlainValues.Names.SelectMany(n => new[] { n, n.ToLowerInvariant(), "APP_" + n, "app" + n[0] + n[1..].ToLowerInvariant(), "App__" + n }))
        {
            Shown($"{name}={value}\n", $"it is {value}").Should().Be($"it is {value}", name);
            Shown($"{name}={Value}\n", $"it is {Value}").Should().Be($"it is [secret {name}]", "a key is one under a plain name as well");
        }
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
    [InlineData("USERNAME_HINT")]
    [InlineData("SUBTITLE")]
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
    [InlineData($"http://app:{Value}@localhost:5173", false)]
    [InlineData("http://app@localhost:5173", false)]
    [InlineData($"http://localhost:5173/?key={Value}", false)]
    [InlineData($"http://localhost:5173/#{Value}", false)]
    public void An_address_of_this_machine_is_shown_unless_it_holds_a_user_or_a_query(string address, bool shown) =>
        Shown($"SITE_URL={address}\n", $"at {address} now").Should().Be(shown ? $"at {address} now" : "at [secret SITE_URL] now");

    [Fact]
    public void The_name_of_a_folder_the_project_lies_in_is_shown_there_and_hidden_in_another_project()
    {
        const string env = "STORE=invoices4shop\nLONGER=invoices4shop2\n";
        const string text = "/home/ana/invoices4shop/src and invoices4shop2";

        Secrets(Folder("invoices4shop", (".env", env))).Refresh().Hide(text).Should().Be("/home/ana/invoices4shop/src and [secret LONGER]");
        Secrets(Folder("other", (".env", env))).Refresh().Hide(text).Should().Be("/home/ana/[secret STORE]/src and [secret LONGER]");
        var above = Path.Combine(Folder("invoices4shop"), "web");
        Directory.CreateDirectory(above);
        File.WriteAllText(Path.Combine(above, ".env"), env);
        Secrets(above).Refresh().Hide(text).Should().Be("/home/ana/invoices4shop/src and [secret LONGER]", "a folder above it is in every path too");
    }

    [Fact]
    public void A_value_that_was_hidden_stays_hidden_under_a_plainer_name_and_after_its_file_is_renamed()
    {
        const string value = "shop2024prod";
        Shown($"APP_NAME={value}\n", value).Should().Be(value);
        var project = Folder("shop", (".env", $"API_TOKEN={value}\n"));
        var secrets = Secrets(project);
        secrets.Refresh().Hide(value).Should().Be("[secret API_TOKEN]");

        File.WriteAllText(Path.Combine(project, ".env"), $"APP_NAME={value}\n");
        secrets.Refresh().Hide(value).Should().Be("[secret API_TOKEN]");
        File.Move(Path.Combine(project, ".env"), Path.Combine(project, "settings.txt"));
        secrets.Refresh().Hide(value).Should().Be("[secret API_TOKEN]");
    }

    // ---- a key where it is not the whole value ------------------------------------------------

    [Theory]
    [InlineData("SENTRY_HOST=https://zq81abcdef99zq81@o1.x.test", "https://zq81abcdef99zq81@o1.x.test")]
    [InlineData("SERVICE_HOST=https://x.test/in?token=zq81abcdef99zq81", "https://x.test/in?token=zq81abcdef99zq81")]
    [InlineData("API_KEYS=zq81abcdef99zq81,yw72ghijkl88", "using zq81abcdef99zq81")]
    [InlineData("GOOGLE_CREDENTIALS={\"type\":\"service_account\",\"private_key\":\"zq81abcdef99zq81\"}", "private_key: zq81abcdef99zq81")]
    [InlineData("API_URL=https://api.x.test/v1?token=zq81abcdef99zq81", "GET /v1?token=zq81abcdef99zq81 200")]
    [InlineData("GIT_URL=https://zq81abcdef99zq81@github.test/a/b.git", "origin https://zq81abcdef99zq81@github.test/a/c.git (push)")]
    [InlineData("WEBHOOK_URL=https://hooks.x.test/services/T0/zq81abcdef99zq81", "POST /services/T0/zq81abcdef99zq81 200")]
    [InlineData("AUTH_HEADER=Bearer zq81abcdef99zq81", "token zq81abcdef99zq81")]
    [InlineData("BASIC_AUTH=ana:zq81abcdef99zq81", "password zq81abcdef99zq81")]
    [InlineData("REDIS=cache.test:6379,password=zq81abcdef99zq81,ssl=True", "AUTH zq81abcdef99zq81")]
    [InlineData("KEY=zq81\\ abcdef99zq81", "zq81 abcdef99zq81")]
    [InlineData("KEY=zq81\\$abcdef99zq81", "zq81$abcdef99zq81")]
    [InlineData("2FA_SECRET=zq81abcdef99zq81", "2FA_SECRET=zq81abcdef99zq81")]
    [InlineData("declare -x KEY=\"zq81abcdef99zq81\"", "declare -x KEY=\"zq81abcdef99zq81\"")]
    [InlineData("readonly KEY=zq81abcdef99zq81", "readonly KEY=zq81abcdef99zq81")]
    [InlineData("WEBHOOK_URL=http://localhost:3000/hooks/zq81abcdef99zq81", "http://localhost:3000/hooks/zq81abcdef99zq81")]
    [InlineData("A=\"open\nKEY=\"zq81abcdef99zq81\"", "KEY=\"zq81abcdef99zq81\"")]
    [InlineData("DATA_DIR=\"C:\\data\\\"\nKEY=\"zq81abcdef99zq81\"", "KEY=\"zq81abcdef99zq81\"")]
    [InlineData("A=\"open\nKEY=zq81abcdef99zq81\nB=\"x\"", "the key is zq81abcdef99zq81")]
    [InlineData("#KEY=zq81abcdef99zq81 old one", "#KEY=zq81abcdef99zq81 old one")]
    [InlineData("## KEY=zq81abcdef99zq81", "## KEY=zq81abcdef99zq81")]
    [InlineData("\"KEY\"=\"zq81abcdef99zq81\"", "\"KEY\"=\"zq81abcdef99zq81\"")]
    [InlineData("KEY=zq81abcdef99zq81,", "{\"key\":\"zq81abcdef99zq81\"}")]
    [InlineData("CACHE=cache.test:6379,password=zq81,abcdef99zq81,ssl=True,abortConnect=False", "AUTH zq81,abcdef99zq81")]
    [InlineData("REPORT_URL=https://x.test/r?name=shop&api_key=zq81abcdef99zq81&page=2", "?api_key=zq81abcdef99zq81")]
    [InlineData("FILES_URL=https://x.test/a.png?X-Amz-Signature=zq81abcdef99zq81", "signature zq81abcdef99zq81")]
    [InlineData("HOOK_PATH=/services/T0/zq81abcdef99zq81", "POST /services/T0/zq81abcdef99zq81")]
    [InlineData("REPORTS=https://x.test/hooks/zq81abcdef99zq81", "https://x.test/hooks/zq81abcdef99zq81")]
    [InlineData("QUEUE_USER=zq81abcdef99zq81", "user zq81abcdef99zq81")]
    [InlineData("SHOP=zq81abcdef99zq81", "it is zq81abcdef99zq81")]
    [InlineData("A='open\nKEY='zq81abcdef99zq81'\nB=1", "KEY='zq81abcdef99zq81'")]
    public void A_key_in_a_longer_value_or_an_odd_line_is_hidden(string env, string printed) => Shown(env + "\n", printed).Should().NotContain("abcdef99zq81");

    [Theory]
    [InlineData("DB_PASSWORD=invoices")]
    [InlineData("SHOP_KEY=invoices")]
    [InlineData("API_TOKEN=shop.settings")]
    [InlineData("SESSION_SECRET=correct-horse")]
    [InlineData("DB_PWD=uploads/files")]
    [InlineData("PROXY_AUTH=invoices")]
    [InlineData("SENTRY_DSN=https://o1.x.test/invoices")]
    [InlineData("STORE_WEBHOOK=https://x.test/invoices")]
    [InlineData("COOKIE_SALT=invoices")]
    [InlineData("SMTP_CREDENTIAL=invoices")]
    [InlineData("PRIVATE_NOTE=invoices")]
    [InlineData("ADMIN_PIN=dragonfly")]
    [InlineData("JWT=correct-horse")]
    [InlineData("SESSION=correct-horse")]
    [InlineData("RCON=correct-horse")]
    [InlineData("STORE=correct horse battery")]
    [InlineData("STORE=qwrtzplkjhg")]
    [InlineData("STORE=aBcDeFgHiJ")]
    [InlineData("STORE=abcdefghijklmnopqrstuv")]
    public void A_plain_word_is_hidden_where_its_name_says_it_is_a_secret_and_a_value_that_is_no_name_everywhere(string env)
    {
        var value = env[(env.IndexOf('=') + 1)..];
        Shown(env + "\n", $"it is {value}").Should().StartWith($"it is [secret {env[..env.IndexOf('=')]}]");
    }

    [Theory]
    [InlineData("POSTGRES_DB=invoices", "SELECT * FROM invoices;")]
    [InlineData("POSTGRES_USER=invoices", "src/invoices/index.ts")]
    [InlineData("DB_DATABASE=customers", "src/customers/index.ts")]
    [InlineData("QUEUE_CONNECTION=database", "app/database/migrations")]
    [InlineData("CACHE_DRIVER=memcached", "Starting memcached")]
    [InlineData("DJANGO_SETTINGS_MODULE=shop.settings", "from shop.settings import DEBUG")]
    [InlineData("FLASK_APP=app.main", "running app.main")]
    [InlineData("UPLOAD_DIR=uploads/files", "uploads/files/a.png")]
    [InlineData("OPENAI_MODEL=gpt-4o-mini", "using gpt-4o-mini")]
    [InlineData("BASE_URL=https://example.com", "fetch https://example.com/a")]
    [InlineData("LOG_FORMAT=combined", "combined coverage")]
    [InlineData("GIT_AUTHOR_NAME=Ana Example", "Author: Ana Example <ana@x.test>")]
    [InlineData("AUTHOR_NAME=Ana Example", "by Ana Example")]
    [InlineData("DATABASE_URL=postgres://db:5432/shop", "at postgres://db:5432/shop")]
    [InlineData("CORS_ORIGINS=https://a.x.test,https://b.x.test:8443/app", "https://a.x.test,https://b.x.test:8443/app")]
    [InlineData("GIT_REMOTE=ssh://git@github.test/ana/shop", "by git at github.test")]
    [InlineData("APP_KIND=InvoiceService", "InvoiceService started")]
    [InlineData("DB_DATABASE=shop2024", "use shop2024")]
    [InlineData("STATIC_DIR=/srv/shop2/static", "in /srv/shop2/static")]
    [InlineData("AUTHOR=ana", "Author")]
    [InlineData("QUEUES=mail,invoices,reports", "mail,invoices,reports")]
    [InlineData("API_URL=https://x.test/r?key=invoices", "SELECT * FROM invoices")]
    public void An_ordinary_value_is_shown(string env, string printed) => Shown(env + "\n", printed).Should().Be(printed);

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
        secrets.Marked.Should().Equal(new MarkedLine(Path.Combine(project, ".env"), "OTHER", null));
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
            .And.Match(text => name.Contains('_', StringComparison.Ordinal) ? text.Contains($"Write '\"${name}\"' in its place") : !text.Contains('$'), "bash knows no variable with a dot or a hyphen in its name");
    }

    [Fact]
    public void The_password_inside_an_address_is_had_with_the_address()
    {
        var secrets = Secrets(Folder("shop", (".env", $"STORE_URL=postgres://app:{Value}@db/app\n")));

        Refusal(secrets, "psql postgres://app:[secret STORE_URL.password]@db/app").Should()
            .Contain("[secret STORE_URL.password] is the password inside the value of STORE_URL, so use that value whole.").And.Contain("Write \"$STORE_URL\" in its place");
    }
}
