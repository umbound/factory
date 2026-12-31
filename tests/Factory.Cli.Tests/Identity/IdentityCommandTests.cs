using System.CommandLine;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Cli.Identity;
using Factory.Core.Identity;
using Factory.Core.Processes;
using Factory.Core.Storage;
using Factory.Core.Tests;
using Factory.Core.Tests.Fakes;

namespace Factory.Cli.Tests.Identity;

/// <summary><c>rig factory token</c> and <c>rig factory gh</c> over a generated key. Output never contains the token.</summary>
public sealed class IdentityCommandTests : IDisposable
{
    private const string Token = "ghs_exampletoken";

    private readonly TempDir _dir = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    private readonly FakeProc _proc = new();
    private readonly RecordingHttp _http = new();
    private readonly RSA _rsa = RSA.Create(2048);

    public void Dispose()
    {
        _rsa.Dispose();
        _http.Dispose();
        _out.Dispose();
        _err.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Gh_runs_with_the_installation_token_and_the_transcript_omits_it()
    {
        var key = _dir.File("private-key.pem");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(key, _rsa.ExportPkcs8PrivateKeyPem(), token);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var config = _dir.File("config.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { role = "factory", tools = new { factory = new { app_id = "6327930", key_path = key } } }), token);
        _http.Routes["https://api.github.com/app/installations"] = """[{"id":42,"account":{"login":"rtkelly13"}}]""";
        _http.Routes["https://api.github.com/app/installations/42/access_tokens"] = "{\"token\":\"" + Token + "\",\"expires_at\":\"2099-01-01T00:00:00Z\"}";
        _proc.Answer(new Ran(0, string.Empty, string.Empty), "gh");
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["gh", "--account", "rtkelly13", "--", "pr", "view", "523", "--repo", "rtkelly13/rig", "--", "--json", "number"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(0, code);
        var gh = Assert.Single(_proc.Requests, request => request.Argv[0] == "gh");
        Assert.Equal(["gh", "pr", "view", "523", "--repo", "rtkelly13/rig", "--", "--json", "number"], gh.Argv);
        _proc.Requests.Clear();
        var search = await BuildRoot(command).Parse(["gh", "--account", "rtkelly13", "--", "search", "issues", "--", "--account"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);
        Assert.Equal(0, search);
        var searched = Assert.Single(_proc.Requests, request => request.Argv[0] == "gh");
        Assert.Equal(["gh", "search", "issues", "--", "--account"], searched.Argv);
        Assert.Equal(Token, gh.Environment["GH_TOKEN"]);
        Assert.Equal("github.com", gh.Environment["GH_HOST"]);
        Assert.DoesNotContain(Token, _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, _err.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("minted", _out.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("minted account=rtkelly13 expires_at=2099-01-01T00:00:00Z", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unconfigured_machine_does_not_call_github()
    {
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(_dir.File("missing.json"), _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["token", "--account", "rtkelly13"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, TestContext.Current.CancellationToken);

        Assert.Equal(1, code);
        Assert.Equal($"role=unset path={MachineConfig.MachineFile(_dir.Path)}\n", _err.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public async Task A_personal_machine_does_not_mint_even_when_the_key_is_configured()
    {
        var key = _dir.File("private-key.pem");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(key, _rsa.ExportPkcs8PrivateKeyPem(), token);
        var config = _dir.File("config.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { role = "personal", tools = new { factory = new { app_id = "6327930", key_path = key } } }), token);
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["token", "--account", "rtkelly13"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(1, code);
        Assert.Equal("role=personal\n", _err.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Empty(_http.Requested);
        Assert.DoesNotContain("PRIVATE KEY", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_reports_an_unset_machine_and_a_personal_one()
    {
        using var client = _http.Client();
        var unset = new IdentityCommand(new FactoryHost(_dir.File("missing.json"), _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);
        var unsetCode = await BuildRoot(unset).Parse(["doctor"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, TestContext.Current.CancellationToken);

        Assert.Equal(1, unsetCode);
        Assert.Contains("role=unset", _out.ToString(), StringComparison.Ordinal);

        var key = _dir.File("private-key.pem");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(key, _rsa.ExportPkcs8PrivateKeyPem(), token);
        var config = _dir.File("personal.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { role = "personal", tools = new { factory = new { app_id = "6327930", key_path = key } } }), token);
        await using var personalOut = new StringWriter();
        var personal = new IdentityCommand(new FactoryHost(config, _dir.Path, Path.Join(_dir.Path, "personal.db")), _proc, client, TimeProvider.System, personalOut, _err);
        var personalCode = await BuildRoot(personal).Parse(["doctor"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = personalOut, Error = _err }, token);

        Assert.Equal(0, personalCode);
        Assert.Equal("role=personal\n", personalOut.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Token_prints_the_mint_and_a_bad_role_is_refused()
    {
        var key = _dir.File("private-key.pem");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(key, _rsa.ExportPkcs8PrivateKeyPem(), token);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var config = _dir.File("config.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { role = "factory", tools = new { factory = new { app_id = "6327930", key_path = key } } }), token);
        _http.Routes["https://api.github.com/app/installations"] = """[{"id":42,"account":{"login":"rtkelly13"}}]""";
        _http.Routes["https://api.github.com/app/installations/42/access_tokens"] = "{\"token\":\"" + Token + "\",\"expires_at\":\"2099-01-01T00:00:00Z\"}";
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var minted = await BuildRoot(command).Parse(["token", "--account", "rtkelly13"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);
        var refused = await BuildRoot(command).Parse(["role", "nope"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(0, minted);
        Assert.Contains("minted account=rtkelly13 expires_at=2099-01-01T00:00:00Z", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, _err.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, refused);
        Assert.Contains("role is personal or factory", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_machine_file_names_the_role_and_the_app()
    {
        var key = _dir.File("private-key.pem");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(key, "not-a-key", token);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Directory.CreateDirectory(Path.Join(_dir.Path, ".rig"));
        await File.WriteAllTextAsync(
            MachineConfig.MachineFile(_dir.Path),
            JsonSerializer.Serialize(new { schema = MachineConfig.MachineSchema, role = "factory", factory = new { app_id = "6327930", key_path = key } }),
            token);
        var workspace = _dir.File("config.json");
        await File.WriteAllTextAsync(workspace, """{"role":"personal"}""", token);
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(workspace, _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["doctor"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(0, code);
        var output = _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("role=factory", output, StringComparison.Ordinal);
        Assert.Contains($"present app_id=6327930 key={key}", output, StringComparison.Ordinal);
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public async Task The_role_row_is_this_machine_and_it_wins_over_the_json_file()
    {
        var db = Path.Join(_dir.Path, "rig.db");
        var config = _dir.File("config.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(config, """{"role":"factory"}""", token);
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, db), _proc, client, TimeProvider.System, _out, _err);

        var set = await BuildRoot(command).Parse(["role", "personal"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);
        Assert.Equal(0, set);
        Assert.Equal("role=personal\n", _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));

        using (var connection = Factory.Core.Storage.FactoryDatabase.Open(db))
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO machine_role(machine_id, role, updated_at) VALUES ('peer', 'factory', '2020-01-01T00:00:00Z')";
            await insert.ExecuteNonQueryAsync(token);
        }

        _out.GetStringBuilder().Clear();
        var shown = await BuildRoot(command).Parse(["role"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(0, shown);
        Assert.Equal("role=personal\n", _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public async Task Machines_lists_the_factory_fleet_and_does_not_create_a_missing_database()
    {
        var db = Path.Join(_dir.Path, "rig.db");
        var config = _dir.File("config.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(config, """{"role":"unset"}""", token);
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, db), _proc, client, TimeProvider.System, _out, _err);

        var missing = await BuildRoot(command).Parse(["machines"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(1, missing);
        Assert.Equal("this=- role=unset\nfleet none\n", _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.False(File.Exists(db));

        _out.GetStringBuilder().Clear();
        var joined = await BuildRoot(command).Parse(["role", "factory"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);
        Assert.Equal(0, joined);
        using (var connection = Factory.Core.Storage.FactoryDatabase.Open(db))
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO machine_role(machine_id, role, updated_at) VALUES ('peer', 'factory', '2020-01-01T00:00:00Z')";
            await insert.ExecuteNonQueryAsync(token);
        }

        _out.GetStringBuilder().Clear();
        var listed = await BuildRoot(command).Parse(["machines"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);
        var output = _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Equal(0, listed);
        Assert.Contains("role=factory", output, StringComparison.Ordinal);
        Assert.Contains("fleet peer\n", output, StringComparison.Ordinal);
        Assert.Matches("fleet [0-9a-f]{32} local", output);
        Assert.DoesNotContain("fleet none", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Machines_prints_the_local_id_when_this_machine_has_no_role_row()
    {
        var db = Path.Join(_dir.Path, "rig.db");
        var token = TestContext.Current.CancellationToken;
        const string id = "77ca52c7094e444e9a58bf7f4b50d435";
        _ = FactoryDatabase.Migrate(db);
        using (var connection = FactoryDatabase.Open(db))
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO local_machine(id, machine_id, event_seq) VALUES (1, $id, 0);
                INSERT INTO machine_role(machine_id, role, updated_at) VALUES ('peer', 'factory', '2020-01-01T00:00:00Z');
                """;
            insert.Parameters.AddWithValue("$id", id);
            await insert.ExecuteNonQueryAsync(token);
        }

        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(_dir.File("missing.json"), _dir.Path, db), _proc, client, TimeProvider.System, _out, _err);
        var code = await BuildRoot(command).Parse(["machines"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(1, code);
        Assert.Equal($"this={id} role=unset\nfleet peer\n", _out.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
    }
    [Fact]
    public async Task Gh_auth_is_refused_before_a_token_is_minted_or_a_process_runs()
    {
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(_dir.File("missing.json"), _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["gh", "--account", "rtkelly13", "auth", "token"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, TestContext.Current.CancellationToken);

        Assert.Equal(1, code);
        Assert.Contains("gh auth is not run", _err.ToString(), StringComparison.Ordinal);
        Assert.Empty(_http.Requested);
        Assert.Empty(_proc.Requests);
    }

    [Fact]
    public async Task A_repository_remote_off_github_com_is_refused_before_a_token_is_minted()
    {
        var config = _dir.File("config.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { role = "factory", tools = new { factory = new { app_id = "6327930", key_path = _dir.File("private-key.pem") } } }), token);
        _proc.Answer(new Ran(0, "origin\tgit@ghe.example.com:owner/repo.git (fetch)\n", string.Empty), "git", "remote", "-v");
        using var client = _http.Client();
        var command = new IdentityCommand(new FactoryHost(config, _dir.Path, Path.Join(_dir.Path, "rig.db")), _proc, client, TimeProvider.System, _out, _err);

        var code = await BuildRoot(command).Parse(["gh", "--account", "rtkelly13", "pr", "view", "1"]).InvokeAsync(new System.CommandLine.InvocationConfiguration { Output = _out, Error = _err }, token);

        Assert.Equal(1, code);
        Assert.Contains("not github.com", _err.ToString(), StringComparison.Ordinal);
        Assert.Empty(_http.Requested);
        Assert.DoesNotContain(_proc.Requests, request => request.Argv[0] == "gh");
    }

    private sealed class RecordingHttp : HttpMessageHandler
    {
        public Dictionary<string, string> Routes { get; } = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        public HttpClient Client() => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            Requested.Add(request.RequestUri!.OriginalString);
            var json = Routes.TryGetValue(request.RequestUri.OriginalString, out var routed) ? routed : string.Empty;
            var status = Routes.ContainsKey(request.RequestUri.OriginalString) ? HttpStatusCode.OK : HttpStatusCode.NotFound;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
        }
    }

    private static RootCommand BuildRoot(IdentityCommand command)
    {
        var root = new RootCommand();
        foreach (var sub in command.BuildCommands())
        {
            root.Subcommands.Add(sub);
        }

        return root;
    }
}
