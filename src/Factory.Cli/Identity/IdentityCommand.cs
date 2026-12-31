#pragma warning disable RS0030 // Legacy System.CommandLine subcommand surface for passthrough gh arguments
using System.CommandLine;
using Factory.Core.Identity;
using Factory.Core.Processes;
using Factory.Core.Storage;

namespace Factory.Cli.Identity;

/// <summary>Where <c>factory</c> identity commands look: this machine's home, config, and SQLite state.</summary>
/// <param name="ConfigPath"><c>$WORKSPACE_HOME/config.json</c>, else <c>~/.workspace/config.json</c>. <c>~/.rig/machine.json</c> under <paramref name="Home"/> is read first.</param>
/// <param name="Home">The home folder. <c>~/.rig/machine.json</c> lives here, and a leading <c>~</c> in the key path stands for it.</param>
/// <param name="DbPath">This machine's database path (<c>factory.db</c> or shared <c>rig.db</c>). The role row for its own id wins over JSON files.</param>
/// <param name="GitHubRepo">The <c>GH_REPO</c> variable. A host other than github.com is refused before a token is minted.</param>
internal sealed record FactoryHost(string ConfigPath, string Home, string DbPath, string? GitHubRepo = null);

/// <summary>
/// Software factory GitHub App identity commands on this machine: <c>doctor</c>, <c>token</c>, <c>gh</c>,
/// <c>machines</c>, and <c>role</c>. Tokens are minted locally and never printed.
/// </summary>
internal sealed class IdentityCommand(FactoryHost host, IProc proc, HttpClient http, TimeProvider time, TextWriter output, TextWriter error)
{
    /// <summary>Builds the identity commands to attach to the root CLI.</summary>
    public IReadOnlyList<Command> BuildCommands() =>
    [
        Doctor(),
        Machines(),
        Role(),
        Token(),
        Gh(),
    ];

    private Command Doctor()
    {
        var doctor = new Command("doctor", "Whether this machine's factory GitHub App id and private key are ready. Never prints or opens the key.");
        doctor.SetAction((_, cancellationToken) => DoctorAsync(cancellationToken));
        return doctor;
    }

    private Command Token()
    {
        var account = AccountOption();
        var token = new Command("token", "Mint or reuse an installation token. Prints the expiry, never the token.") { account };
        token.SetAction((parsed, cancellationToken) => TokenAsync(parsed.GetValue(account)!, cancellationToken));
        return token;
    }

    private Command Gh()
    {
        var account = AccountOption();
        var gh = new Command("gh", "Run gh against github.com with this machine's installation token. Refuses gh auth. The expiry line goes to stderr.") { account };
        gh.TreatUnmatchedTokensAsErrors = false;
        gh.SetAction((parsed, cancellationToken) => GhAsync(parsed.GetValue(account)!, Args(parsed), cancellationToken));
        return gh;
    }

    private Command Machines()
    {
        var machines = new Command("machines", "The machines in the factory database. A factory row is in the bot fleet. This machine writes only its own row.");
        machines.SetAction((_, cancellationToken) => MachinesAsync(cancellationToken));
        return machines;
    }

    private Command Role()
    {
        var value = new Argument<string?>("role")
        {
            Description = "personal or factory. Omit it to print the role this machine acts on.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var role = new Command("role", "Record this machine's role in the factory database. A peer's row is never read or written.") { value };
        role.SetAction((parsed, cancellationToken) => RoleAsync(parsed.GetValue(value), cancellationToken));
        return role;
    }

    private async Task<int> DoctorAsync(CancellationToken cancellationToken)
    {
        var view = Acting();
        await output.WriteLineAsync(RoleLine(view.Role), cancellationToken).ConfigureAwait(false);
        if (view.Role != MachineRole.Factory)
        {
            return view.Role == MachineRole.Personal ? 0 : 1;
        }

        var report = FactoryKey.Inspect(view.App, File.Exists, Mode);
        await output.WriteLineAsync(FactoryKey.Line(report), cancellationToken).ConfigureAwait(false);
        return FactoryKey.ExitCode(report.State);
    }

    private async Task<int> TokenAsync(string account, CancellationToken cancellationToken)
    {
        if (await EnsureAsync(account, cancellationToken).ConfigureAwait(false) is not { } result)
        {
            return 1;
        }

        await output.WriteLineAsync(result.Line, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> GhAsync(string account, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (FactoryGh.Reject(args, host.GitHubRepo) is { } rejected)
        {
            await error.WriteLineAsync(rejected, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        var view = Acting();
        if (view.Role != MachineRole.Factory)
        {
            await error.WriteLineAsync(RoleLine(view.Role), cancellationToken).ConfigureAwait(false);
            return 1;
        }

        if (view.App is not { } app)
        {
            await error.WriteLineAsync("unconfigured", cancellationToken).ConfigureAwait(false);
            return 1;
        }

        var remotes = await proc.RunAsync(new ProcRequest(["git", "remote", "-v"]), cancellationToken).ConfigureAwait(false);
        if (remotes.Code == 0 && FactoryGh.ForeignRemote(remotes.Out) is not null)
        {
            await error.WriteLineAsync("The repository remote is not github.com.", cancellationToken).ConfigureAwait(false);
            return 1;
        }

        FactoryTokenResult result;
        try
        {
            result = await FactorySession.EnsureAsync(app, account, http, time, cancellationToken).ConfigureAwait(false);
        }
        catch (FactoryTokenException e)
        {
            await error.WriteLineAsync(e.Message, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        await error.WriteLineAsync(result.Line, cancellationToken).ConfigureAwait(false);
        var ran = await proc.RunAsync(FactoryToken.Gh(args, result.Credential.Token), cancellationToken).ConfigureAwait(false);
        if (ran.Code == Ran.NotFound && ran.Err.Length > 0)
        {
            await error.WriteLineAsync(ran.Err, cancellationToken).ConfigureAwait(false);
        }

        return ran.Code;
    }

    private async Task<FactoryTokenResult?> EnsureAsync(string account, CancellationToken cancellationToken)
    {
        var view = Acting();
        if (view.Role != MachineRole.Factory)
        {
            await error.WriteLineAsync(RoleLine(view.Role), cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (view.App is not { } app)
        {
            await error.WriteLineAsync("unconfigured", cancellationToken).ConfigureAwait(false);
            return null;
        }

        try
        {
            return await FactorySession.EnsureAsync(app, account, http, time, cancellationToken).ConfigureAwait(false);
        }
        catch (FactoryTokenException e)
        {
            await error.WriteLineAsync(e.Message, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<int> MachinesAsync(CancellationToken cancellationToken)
    {
        var role = Acting().Role;
        var members = LocalMachine.Machines(host.DbPath);
        var mine = LocalMachine.Id(host.DbPath);
        await output.WriteLineAsync($"this={mine ?? "-"} role={MachineConfig.RoleName(role)}", cancellationToken).ConfigureAwait(false);
        var fleet = members.Where(member => member.Role == MachineRole.Factory).ToArray();
        if (fleet.Length == 0)
        {
            await output.WriteLineAsync("fleet none", cancellationToken).ConfigureAwait(false);
        }

        foreach (var member in fleet)
        {
            await output.WriteLineAsync(member.Local ? $"fleet {member.MachineId} local" : $"fleet {member.MachineId}", cancellationToken).ConfigureAwait(false);
        }

        return role == MachineRole.Unset ? 1 : 0;
    }

    private async Task<int> RoleAsync(string? requested, CancellationToken cancellationToken)
    {
        if (requested is null)
        {
            var role = Acting().Role;
            await output.WriteLineAsync(RoleLine(role), cancellationToken).ConfigureAwait(false);
            return role == MachineRole.Unset ? 1 : 0;
        }

        if (!requested.Equals("personal", StringComparison.OrdinalIgnoreCase) && !requested.Equals("factory", StringComparison.OrdinalIgnoreCase))
        {
            await error.WriteLineAsync("role is personal or factory", cancellationToken).ConfigureAwait(false);
            return 1;
        }

        var chosen = requested.Equals("personal", StringComparison.OrdinalIgnoreCase) ? MachineRole.Personal : MachineRole.Factory;
        LocalMachine.SetRole(host.DbPath, chosen, time);
        await output.WriteLineAsync(RoleLine(chosen), cancellationToken).ConfigureAwait(false);
        return 0;
    }

    private MachineView Acting()
    {
        var view = MachineConfig.Load(host.Home, host.ConfigPath);
        return view with { Role = LocalMachine.Effective(host.DbPath, view.Role) };
    }

    private string RoleLine(MachineRole role) =>
        role == MachineRole.Unset
            ? $"role=unset path={MachineConfig.MachineFile(host.Home)}"
            : $"role={MachineConfig.RoleName(role)}";

    private static Option<string> AccountOption() =>
        new("--account") { Description = "The GitHub account whose installation this machine mints for.", Required = true };

    private static List<string> Args(ParseResult parsed)
    {
        var tokens = parsed.UnmatchedTokens;
        var start = tokens.Count > 0 && tokens[0] == "--" ? 1 : 0;
        return tokens.Skip(start).ToList();
    }

    private static int? Mode(string path) =>
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? (int)File.GetUnixFileMode(path) : null;
}
