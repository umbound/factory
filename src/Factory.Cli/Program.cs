#pragma warning disable RS0030 // Root composition over System.CommandLine
using System.CommandLine;
using Factory.Cli.Bots;
using Factory.Cli.Identity;
using Factory.Core.Identity;
using Factory.Core.Processes;

namespace Factory.Cli;

/// <summary>Entry point for the standalone software factory CLI (<c>factory</c>).</summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var workspaceHome = Environment.GetEnvironmentVariable("WORKSPACE_HOME");
        var configPath = string.IsNullOrWhiteSpace(workspaceHome)
            ? Path.Join(home, ".workspace", "config.json")
            : Path.Join(workspaceHome, "config.json");
        var codeRoot = ResolveCodeRoot(home);
        var dbPath = ResolveDbPath(home);

        var proc = new SystemProc();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        var root = new RootCommand("Software factory CLI: ADR 0031 work machines, bot fleet runner, Beads memory, and GitHub App identity.");
        root.Subcommands.Add(BotsHandler.Build(
            new BotsHost(
                DefaultMachinesDocPath: ResolveRepoFile("docs", "factory", "machines.md"),
                DefaultBotsConfigPath: ResolveRepoFile("config", "bots.json"),
                DbPath: dbPath,
                DefaultMemoryRepoPath: Path.Join(codeRoot, "rtkelly-labs", "estate-memory"),
                Proc: proc,
                Clock: TimeProvider.System,
                FindExecutable: ProgramPath.Find,
                TokenProvider: CreateInstallationTokenProvider(home, configPath, dbPath, http)),
            Console.Out,
            Console.Error));

        var identity = new IdentityCommand(
            new FactoryHost(
                ConfigPath: configPath,
                Home: home,
                DbPath: dbPath,
                GitHubRepo: Environment.GetEnvironmentVariable("GH_REPO")),
            proc,
            http,
            TimeProvider.System,
            Console.Out,
            Console.Error);
        foreach (var command in identity.BuildCommands())
        {
            root.Subcommands.Add(command);
        }

        return await root.Parse(args).InvokeAsync().ConfigureAwait(false);
    }

    private static Func<string, CancellationToken, Task<string?>> CreateInstallationTokenProvider(
        string home,
        string configPath,
        string dbPath,
        HttpClient http) =>
        async (account, cancellationToken) =>
        {
            var view = MachineConfig.Load(home, configPath);
            var role = Factory.Core.Storage.LocalMachine.Effective(dbPath, view.Role);
            if (role != Factory.Core.Storage.MachineRole.Factory || view.App is not { } app)
            {
                return null;
            }

            var result = await FactorySession.EnsureAsync(app, account, http, TimeProvider.System, cancellationToken).ConfigureAwait(false);
            return result.Credential.Token;
        };

    private static string ResolveCodeRoot(string home)
    {
        if (Environment.GetEnvironmentVariable("CODE_ROOT") is { Length: > 0 } configured)
        {
            return configured;
        }

        var work = Path.Join(home, "Work");
        return Directory.Exists(work) ? work : Path.Join(home, "code");
    }

    private static string ResolveDbPath(string home)
    {
        if (Environment.GetEnvironmentVariable("FACTORY_DB_PATH") is { Length: > 0 } configured)
        {
            return configured;
        }

        var dataRoot = OperatingSystem.IsMacOS()
            ? Path.Join(home, "Library", "Application Support")
            : OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                    ? xdg
                    : Path.Join(home, ".local", "share");

        return Path.Join(dataRoot, "factory", "factory.db");
    }

    private static string ResolveRepoFile(params string[] segments)
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        while (dir is not null)
        {
            var candidate = Path.Join([dir.FullName, .. segments]);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return Path.Join([Environment.CurrentDirectory, .. segments]);
    }
}
