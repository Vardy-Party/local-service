using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 62: the Linux snap daemon ran as root, so the VPN profile (sealed to the <c>vardyparty</c> account, never root) could not be
/// stored. The daemon now creates the account and re-executes itself as it. These tests pin what it does to the machine through
/// <see cref="ISnapHost"/>; the real snap install and upgrade are exercised by the "Snap end to end" CI job
/// (<c>.github/scripts/snap-e2e.sh</c>).
/// </summary>
public sealed class SnapServiceAccountTests
{
    private const string Exe = "/snap/vardyparty-local-service/x1/opt/vardyparty-local-service/VardyParty.LocalService";
    private const string Common = "/var/snap/vardyparty-local-service/common";
    private const string RootShare = "/root/.local/share/VardyParty.LocalService";

    private sealed class Replaced : Exception;

    private sealed class FakeHost : ISnapHost
    {
        public bool IsLinux { get; init; } = true;
        public uint EffectiveUserId { get; init; }
        public Dictionary<string, string?> Environment { get; } = new()
        {
            ["SNAP_NAME"] = SnapServiceAccount.SnapName,
            ["SNAP_COMMON"] = Common
        };
        public string RootStateDirectory { get; init; } = RootShare;
        public (uint Uid, uint Gid)? Account { get; set; }
        public bool UseraddCreatesTheAccount { get; init; } = true;
        public string? FailingProgram { get; init; }
        public HashSet<string> Directories { get; } = [];
        public HashSet<string> RootOwned { get; } = [];
        public Dictionary<string, string> Files { get; } = [];
        public List<string> Commands { get; } = [];
        public IReadOnlyList<string>? Executed { get; private set; }

        public string? Variable(string name) => Environment.GetValueOrDefault(name);

        public bool TryFindAccount(string name, out uint uid, out uint gid)
        {
            (uid, gid) = Account ?? default;
            return Account is not null;
        }

        public void Run(string program, params string[] arguments)
        {
            Commands.Add(string.Join(' ', [program, .. arguments]));
            if (program == FailingProgram)
            {
                throw new InvalidOperationException(program + " failed");
            }

            if (program.EndsWith("useradd", StringComparison.Ordinal) && UseraddCreatesTheAccount)
            {
                Account = (998, 997);
            }
            else if (program.EndsWith("mkdir", StringComparison.Ordinal))
            {
                Directories.UnionWith(arguments.Where(a => a != "-p"));
            }
            else if (program.EndsWith("mv", StringComparison.Ordinal))
            {
                Directories.Add(arguments[1]);
            }
        }

        public bool DirectoryExists(string path) => Directories.Contains(path);
        public bool IsRootOwnedDirectory(string path) => RootOwned.Contains(path);
        public string? ReadText(string path) => Files.GetValueOrDefault(path);
        public void WriteText(string path, string content) => Files[path] = content;

        public void Exec(string program, IReadOnlyList<string> arguments)
        {
            Executed = [program, .. arguments];
            throw new Replaced();
        }
    }

    private static void Start(FakeHost host, params string[] arguments) =>
        Assert.Throws<Replaced>(() => SnapServiceAccount.DropPrivileges(host, Exe, arguments));

    // Unit
    [Theory]
    [InlineData(false, 0u, SnapServiceAccount.SnapName)] // not Linux
    [InlineData(true, 1000u, SnapServiceAccount.SnapName)] // already not root (also the re-executed service)
    [InlineData(true, 0u, null)] // root outside a snap
    [InlineData(true, 0u, "some-other-snap")]
    public void DropPrivileges_DoesNothingUnlessRootInOurSnap(bool linux, uint euid, string? snapName)
    {
        // Arrange
        var host = new FakeHost { IsLinux = linux, EffectiveUserId = euid };
        host.Environment["SNAP_NAME"] = snapName;

        // Act
        SnapServiceAccount.DropPrivileges(host, Exe, []);

        // Assert
        Assert.Empty(host.Commands);
        Assert.Null(host.Executed);
    }

    [Fact]
    public void TheAccountAndDirectoriesAreTheOnesTheProfileIsSealedTo()
    {
        // Arrange
        var keyDirectory = UnixServiceVpnKeySeal.DirectoryPath;

        // Act
        var profileDirectory = SnapServiceAccount.StateDirectory;

        // Assert
        Assert.Equal("vardyparty", VpnProfileAccess.ServiceAccountName);
        Assert.Equal("/var/lib/vardyparty-local-service", profileDirectory);
        Assert.Equal(keyDirectory, SnapServiceAccount.KeyDirectory);
    }

    // Business rules
    [Fact]
    public void AFreshInstall_CreatesTheAccount_SealsItsDirectories_AndContinuesAsIt()
    {
        // Arrange
        var host = new FakeHost();

        // Act
        Start(host, "--urls", "x");

        // Assert
        Assert.Contains(host.Commands, c => c.StartsWith("/usr/sbin/useradd --system", StringComparison.Ordinal) && c.EndsWith(" vardyparty", StringComparison.Ordinal));
        Assert.Contains($"/bin/chown -R -h 998:997 {SnapServiceAccount.StateDirectory}", host.Commands);
        Assert.Contains($"/bin/chmod 700 {SnapServiceAccount.StateDirectory}", host.Commands);
        Assert.Contains($"/bin/chmod 700 {SnapServiceAccount.KeyDirectory}", host.Commands);
        Assert.Contains($"/bin/chown -R -h 998:997 {Common}/home {Common}/browsers", host.Commands);
        Assert.Equal(
            ["/usr/bin/setpriv", "--reuid=998", "--regid=997", "--init-groups", "--", "/usr/bin/env", $"--chdir={Common}/home", $"HOME={Common}/home", $"XDG_DATA_HOME={Common}/home/.local/share", Exe, "--urls", "x"],
            host.Executed);
    }

    [Theory]
    [InlineData(RootShare)]
    [InlineData("/tmp/VardyParty.LocalService")]
    public void AnUpgradeFromTheRootSnap_CopiesItsStateOnce_BeforeHandingItOver(string oldState)
    {
        // Arrange
        var host = new FakeHost { RootStateDirectory = oldState };
        host.RootOwned.Add(oldState);

        // Act
        Start(host);
        var first = host.Commands.ToList();
        host.Commands.Clear();
        Start(host);

        // Assert
        var copy = first.IndexOf($"/bin/cp -a {oldState} {Common}/.migrating");
        var handOver = first.FindIndex(c => c.EndsWith($"{Common}/home {Common}/browsers", StringComparison.Ordinal) && c.StartsWith("/bin/chown", StringComparison.Ordinal));
        Assert.True(copy >= 0 && copy < handOver);
        Assert.Contains($"/bin/mv {Common}/.migrating {Common}/home/.local/share/VardyParty.LocalService", first);
        Assert.DoesNotContain(host.Commands, c => c.StartsWith("/bin/cp", StringComparison.Ordinal) || c.Contains($"{Common}/home", StringComparison.Ordinal));
    }

    [Fact]
    public void AStateDirectoryThatIsNotRootsOwn_IsNotCopied()
    {
        // Arrange — anybody can create a directory in /tmp
        var host = new FakeHost { RootStateDirectory = "/tmp/VardyParty.LocalService" };
        host.Directories.Add(host.RootStateDirectory);

        // Act
        Start(host);

        // Assert
        Assert.DoesNotContain(host.Commands, c => c.StartsWith("/bin/cp", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/usr/sbin/useradd")]
    [InlineData("/bin/chown")]
    [InlineData("/bin/chmod")]
    public void AnyFailure_EndsTheStart_WithoutRunningAsRoot(string failing)
    {
        // Arrange
        var host = new FakeHost { FailingProgram = failing };

        // Act
        var start = () => SnapServiceAccount.DropPrivileges(host, Exe, []);

        // Assert
        Assert.Throws<InvalidOperationException>(start);
        Assert.Null(host.Executed);
    }

    [Fact]
    public void AnAccountThatDoesNotAppearOrIsRoot_EndsTheStart()
    {
        // Arrange
        var missing = new FakeHost { UseraddCreatesTheAccount = false };
        var root = new FakeHost { Account = (0, 0) };

        // Act
        var withoutAccount = () => SnapServiceAccount.DropPrivileges(missing, Exe, []);
        var withRootAccount = () => SnapServiceAccount.DropPrivileges(root, Exe, []);

        // Assert
        Assert.Throws<InvalidOperationException>(withoutAccount);
        Assert.Throws<InvalidOperationException>(withRootAccount);
        Assert.Null(missing.Executed);
        Assert.Null(root.Executed);
    }
}
