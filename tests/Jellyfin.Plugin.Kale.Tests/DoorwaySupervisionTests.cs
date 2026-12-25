using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kale.Share;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Kale.Tests;

/// <summary>
/// kale#372/#373: the plugin downloads, pins and supervises kale-doorway. A file whose SHA-256 isn't the pinned
/// one is never run; a doorway that dies is restarted; turning sharing off stops it. The doorway here is a
/// stand-in shell script that speaks its control protocol, so this runs anywhere with /bin/sh.
/// </summary>
public sealed class DoorwaySupervisionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kale-doorway-test-" + Guid.NewGuid().ToString("N"));

    public DoorwaySupervisionTests() => Directory.CreateDirectory(_dir);

    [Theory]
    [InlineData(true, null, "1")]
    [InlineData(true, "0", "0")]
    [InlineData(false, null, null)]
    [InlineData(false, "1", "1")]
    public void OnlyLinuxDefaultsToDisablingSendOffload(bool linux, string? inherited, string? expected)
    {
        const string key = "TS_DEBUG_DISABLE_UDP_GSO";
        var child = new Dictionary<string, string?>();
        if (inherited != null)
        {
            child[key] = inherited;
        }

        DoorwayChild.ConfigureTransport(child, linux);

        Assert.Equal(expected, child.GetValueOrDefault(key));
        Assert.Equal(expected == null ? 0 : 1, child.Count);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // A stand-in doorway: notes each start in started.log (next to its key file), says ready, answers requests.
    private const string FakeDoorway = """
        #!/bin/sh
        dir=$(dirname "$2")
        echo "$$" >> "$dir/started.log"
        echo '{"event":"ready","ready":true,"version":"test","relay":{"id":7,"code":"test"}}'
        while IFS= read -r line; do
          id=$(printf '%s' "$line" | sed -n 's/.*"id":\([0-9]*\).*/\1/p')
          case "$line" in
            *'"op":"status"'*) if [ -f "$dir/status-reply" ]; then echo "{\"id\":$id,$(cat "$dir/status-reply")}"; continue; fi ;;
          esac
          case "$line" in
            *'"op":"address"'*) echo "{\"id\":$id,\"ok\":true,\"address\":\"tcTESTADDRESS\"}" ;;
            *'"op":"status"'*) echo "{\"id\":$id,\"ok\":true,\"peers\":[{\"key\":\"nodekey:aa\",\"role\":\"guest\",\"address\":\"203.0.113.9\",\"connected\":true,\"path\":\"direct\",\"conns\":1}]}" ;;
            *'"op":"sync"'*) printf '%s\n' "$line" > "$dir/last-sync.json"; echo "{\"id\":$id,\"ok\":true,\"added\":0,\"removed\":0}" ;;
            *) echo "{\"id\":$id,\"ok\":true}" ;;
          esac
        done
        """;

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private const string Platform = "linux-amd64"; // a name only: the stand-in runs anywhere

    /// <summary>Serves one file, recording each request.</summary>
    private sealed class OneFile : HttpMessageHandler
    {
        private readonly byte[] _body;

        public OneFile(string body) => _body = Encoding.UTF8.GetBytes(body);

        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_body) });
        }
    }

    private DoorwayBinary Binary(string pin, HttpMessageHandler handler, string? package = null) =>
        new(_dir, new Dictionary<string, string> { [Platform] = pin }, "0.1.0", new HttpClient(handler), NullLogger.Instance, package);

    [Fact]
    public async Task PreviewInstallsOnlyTheMatchingBinaryAndRepairsAChangedCache()
    {
        var package = Directory.CreateDirectory(Path.Combine(_dir, "package")).FullName;
        var served = new OneFile("unused");
        var b = Binary(Sha(FakeDoorway), served, package);
        File.WriteAllText(Path.Combine(package, "kale-doorway-linux-arm64"), FakeDoorway);
        var wrongPlatform = await b.Prepare(Platform, null, CancellationToken.None);
        Assert.Equal(DoorwayProblem.UnsupportedPlatform, wrongPlatform.Problem);
        var source = Path.Combine(package, DoorwayPlatform.FileName(Platform));
        File.WriteAllText(source, FakeDoorway);
        var installed = await b.Prepare(Platform, null, CancellationToken.None);
        Assert.Equal(b.PathFor(Platform), installed.Path);
        Assert.Equal(FakeDoorway, File.ReadAllText(installed.Path!));
        File.WriteAllText(installed.Path!, "corrupt cache");
        var repaired = await b.Prepare(Platform, "https://dl.example", CancellationToken.None);
        Assert.Equal(FakeDoorway, File.ReadAllText(repaired.Path!));
        File.Delete(source);
        var cached = await b.Prepare(Platform, null, CancellationToken.None);
        Assert.Equal(installed.Path, cached.Path);
        Assert.Empty(served.Asked);
    }

    [Fact]
    public async Task InvalidPackageIsNeverRunOrSilentlyReplacedByADownload()
    {
        var package = Directory.CreateDirectory(Path.Combine(_dir, "package")).FullName;
        var served = new OneFile(FakeDoorway);
        var b = Binary(Sha(FakeDoorway), served, package);
        File.WriteAllText(Path.Combine(package, DoorwayPlatform.FileName(Platform)), FakeDoorway + "changed");
        var result = await b.Prepare(Platform, "https://dl.example", CancellationToken.None);
        Assert.Null(result.Path);
        Assert.Equal(DoorwayProblem.HashMismatch, result.Problem);
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Empty(served.Asked);
    }

    // THE pin guard: a downloaded file whose SHA-256 isn't the one compiled in is refused and removed, never run.
    [Fact]
    public async Task ADownloadWithTheWrongHashIsRefused()
    {
        var served = new OneFile(FakeDoorway + "\n# tampered\n");
        var (path, problem) = await Binary(Sha(FakeDoorway), served).Prepare(Platform, "https://dl.example/doorway", CancellationToken.None);
        Assert.Null(path);
        Assert.Equal(DoorwayProblem.HashMismatch, problem);
        Assert.Equal(new[] { "https://dl.example/doorway/0.1.0/kale-doorway-linux-amd64" }, served.Asked);
        Assert.Empty(Directory.GetFiles(_dir)); // nothing left behind to run
    }

    [Fact]
    public async Task ADownloadWithThePinnedHashIsKeptAndRunnable()
    {
        var b = Binary(Sha(FakeDoorway), new OneFile(FakeDoorway));
        var (path, problem) = await b.Prepare(Platform, "https://dl.example/doorway/", CancellationToken.None);
        Assert.Null(problem);
        Assert.Equal(b.PathFor(Platform), path);
        Assert.Equal(Sha(FakeDoorway), DoorwayBinary.Sha256Of(path!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(path!).HasFlag(UnixFileMode.UserExecute));
        }
    }

    // A copy already on disk is checked every time; changed, it is deleted, and without a source nothing runs.
    [Fact]
    public async Task AChangedFileOnDiskIsRefused()
    {
        var b = Binary(Sha(FakeDoorway), new OneFile(FakeDoorway));
        File.WriteAllText(b.PathFor(Platform), FakeDoorway + "echo evil\n");
        var (path, problem) = await b.Prepare(Platform, null, CancellationToken.None);
        Assert.Null(path);
        Assert.Equal(DoorwayProblem.NoSource, problem);
        Assert.False(File.Exists(b.PathFor(Platform)));
    }

    [Fact]
    public async Task APlatformWithNoPinIsUnsupported()
    {
        var (path, problem) = await Binary(Sha(FakeDoorway), new OneFile(FakeDoorway)).Prepare("freebsd-amd64", "https://dl.example", CancellationToken.None);
        Assert.Null(path);
        Assert.Equal(DoorwayProblem.UnsupportedPlatform, problem);
    }

    [Fact]
    public void PlatformNames()
    {
        Assert.Equal("linux-amd64", DoorwayPlatform.Name("linux", Architecture.X64));
        Assert.Equal("linux-arm", DoorwayPlatform.Name("linux", Architecture.Arm));
        Assert.Equal("darwin-arm64", DoorwayPlatform.Name("darwin", Architecture.Arm64));
        Assert.Null(DoorwayPlatform.Name("darwin", Architecture.Arm));
        Assert.Null(DoorwayPlatform.Name("linux", Architecture.X86));
        Assert.Equal("kale-doorway-windows-amd64.exe", DoorwayPlatform.FileName("windows-amd64"));
        // Every platform build.sh makes is pinned in this build.
        foreach (var p in new[] { "linux-amd64", "linux-arm64", "linux-arm", "darwin-arm64", "darwin-amd64", "windows-amd64", "windows-arm64" })
        {
            Assert.Matches("^[0-9a-f]{64}$", DoorwayPins.Sha256[p]);
        }
    }

    [Fact]
    public void NoExecMountsAreDetected()
    {
        var mountinfo = new[]
        {
            "22 1 0:21 / / rw,relatime - overlay overlay rw",
            "30 22 0:25 / /config rw,nosuid,nodev,noexec,relatime - ext4 /dev/sdb1 rw",
            "31 22 0:26 / /config\\040two rw,relatime - ext4 /dev/sdc1 rw",
            "32 30 0:27 / /config/data/exec-ok rw,relatime - ext4 /dev/sdd1 rw",
        };
        Assert.True(MountInfo.IsNoExec(mountinfo, "/config/data/kale-doorway"));
        Assert.False(MountInfo.IsNoExec(mountinfo, "/config two/kale-doorway"));
        Assert.False(MountInfo.IsNoExec(mountinfo, "/configs/kale-doorway")); // a prefix by letters only is another mount
        Assert.False(MountInfo.IsNoExec(mountinfo, "/config/data/exec-ok/kale-doorway"));
        Assert.False(MountInfo.IsNoExec(mountinfo, "/var/lib/jellyfin/data/kale-doorway"));
    }

    private sealed class Switches
    {
        public volatile bool Enabled = true;
        public volatile bool CanStart = true;
    }

    private (DoorwayRunner Runner, Switches Switches, OneFile Served) Runner(string servedBody, string pinnedBody)
    {
        var sw = new Switches();
        var served = new OneFile(servedBody);
        var runner = new DoorwayRunner(new DoorwayRunnerOptions
        {
            Folder = _dir,
            Platform = Platform,
            Pins = new Dictionary<string, string> { [Platform] = Sha(pinnedBody) },
            Version = "0.1.0",
            DownloadBase = () => "https://dl.example/doorway",
            Enabled = () => sw.Enabled,
            CanStart = () => sw.CanStart,
            Arguments = () => new[] { "--upstream", "http://127.0.0.1:8096" },
            AllowList = () => new Dictionary<string, string> { ["nodekey:" + new string('a', 64)] = "guest" },
            Http = served,
            Backoff = new[] { TimeSpan.FromMilliseconds(200) },
            Tick = TimeSpan.FromMilliseconds(200),
            ReadyTimeout = TimeSpan.FromSeconds(10),
        }, NullLogger.Instance);
        return (runner, sw, served);
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "timed out waiting for: " + what);
            await Task.Delay(50);
        }
    }

    private string[] Starts() => File.Exists(Path.Combine(_dir, "started.log")) ? File.ReadAllLines(Path.Combine(_dir, "started.log")) : Array.Empty<string>();

    // THE supervision guard: a doorway that dies is started again (with backoff), and its allow list sent again.
    [Fact]
    public async Task ADoorwayThatDiesIsRestarted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (runner, _, _) = Runner(FakeDoorway, FakeDoorway);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        try
        {
            await Until(() => runner.Snapshot().State == DoorwayState.Running, "running");
            Assert.Equal("tcTESTADDRESS", runner.Address());
            Assert.Equal(7, runner.Snapshot().RelayRegion);
            await Until(() => File.Exists(Path.Combine(_dir, "last-sync.json")), "the first sync");
            Assert.Contains("\"guest\"", File.ReadAllText(Path.Combine(_dir, "last-sync.json")));
            var firstPid = runner.Child!.Pid;

            runner.Child!.Kill(); // a crash
            await Until(() => runner.Snapshot().Restarts == 1 && runner.Snapshot().State == DoorwayState.Running && runner.Child?.Pid != firstPid,
                "restarted after it was killed");
            Assert.Equal(2, Starts().Length);
            Assert.Equal("tcTESTADDRESS", runner.Address());
        }
        finally
        {
            cts.Cancel();
            await loop;
        }

        Assert.Equal(DoorwayState.Off, runner.Snapshot().State);
    }

    // kale#394: the helper says null for an empty list. Withdrawing the last invitation must show none left,
    // while an answer that is no answer keeps the last known list.
    [Fact]
    public async Task AnEmptyStatusClearsTheListAndAFailedOneDoesNot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (runner, _, _) = Runner(FakeDoorway, FakeDoorway);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        var reply = Path.Combine(_dir, "status-reply");
        try
        {
            await Until(() => runner.Peers().Count == 1, "one device");

            File.WriteAllText(reply, "\"ok\":false,\"error\":\"badRequest\",\"peers\":null");
            await runner.Refresh(TimeSpan.FromSeconds(5));
            Assert.Single(runner.Peers());

            File.WriteAllText(reply, "\"ok\":true");
            await runner.Refresh(TimeSpan.FromSeconds(5));
            Assert.Single(runner.Peers());

            File.WriteAllText(reply, "\"ok\":true,\"peers\":null");
            await runner.Refresh(TimeSpan.FromSeconds(5));
            Assert.Empty(runner.Peers());
        }
        finally
        {
            cts.Cancel();
            await loop;
        }
    }

    [Fact]
    public async Task TurningSharingOffStopsItAndItWaitsWhileItMayNotRun()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (runner, sw, _) = Runner(FakeDoorway, FakeDoorway);
        sw.CanStart = false; // e.g. Jellyfin not yet restarted to trust the doorway
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        try
        {
            await Until(() => runner.Snapshot().State == DoorwayState.Waiting, "waiting");
            await Task.Delay(500);
            Assert.Empty(Starts()); // never started while it may not run

            sw.CanStart = true;
            runner.Poke();
            await Until(() => runner.Snapshot().State == DoorwayState.Running, "running once it may");
            var child = runner.Child!;

            sw.Enabled = false;
            runner.Poke();
            await Until(() => runner.Snapshot().State == DoorwayState.Off, "off");
            await child.Exited.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(runner.Address());
        }
        finally
        {
            cts.Cancel();
            await loop;
        }
    }

    // A wrong-hash download never runs: the stand-in's start log stays empty, and the state says why.
    [Fact]
    public async Task TheRunnerNeverRunsAWrongHashBinary()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (runner, _, served) = Runner(FakeDoorway + "\n# not the pinned build\n", FakeDoorway);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        try
        {
            await Until(() => runner.Snapshot().State == DoorwayState.Failed, "failed");
            Assert.Equal(DoorwayProblem.HashMismatch, runner.Snapshot().Problem);
            Assert.NotNull(runner.Snapshot().NextAttemptUtc);
            Assert.Single(served.Asked);
            await Task.Delay(300);
            Assert.Empty(Starts());
            Assert.Null(runner.Address());
        }
        finally
        {
            cts.Cancel();
            await loop;
        }
    }

    // Shutting down or uninstalling while the doorway is still starting must not leave it running, orphaned
    // (found by the e2e: a doorway outlived its uninstall).
    [Fact]
    public async Task StoppingWhileItStartsLeavesNothingRunning()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var slow = FakeDoorway.Replace("echo '{\"event\":\"ready\"", "sleep 30\necho '{\"event\":\"ready\"", StringComparison.Ordinal);
        Assert.NotEqual(FakeDoorway, slow);
        var (runner, _, _) = Runner(slow, slow);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        await Until(() => Starts().Length == 1 && runner.Snapshot().State == DoorwayState.Starting, "starting");
        var pid = int.Parse(Starts()[0]);
        cts.Cancel();
        await loop;
        await Until(() => !Alive(pid), "the half-started doorway to be gone", 10);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public async Task UninstallingDeletesTheFolderKeyIncluded()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (runner, _, _) = Runner(FakeDoorway, FakeDoorway);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(() => runner.Run(cts.Token));
        await Until(() => runner.Snapshot().State == DoorwayState.Running, "running");
        File.WriteAllText(runner.KeyPath, "{\"Private\":\"privkey:stand-in\"}");
        var child = runner.Child!;
        cts.Cancel();
        await loop;
        runner.DeleteEverything();
        Assert.True(child.Exited.IsCompleted);
        Assert.False(Directory.Exists(_dir));
    }
}

/// <summary>The allow list the doorway is sent: devices as guests, open invitations' enrolment keys as enrolment-only.</summary>
public class DoorwayAllowListTests
{
    private static readonly DateTime Now = new(2026, 11, 22, 0, 0, 0, DateTimeKind.Utc);
    private static string K(char c) => "nodekey:" + new string(c, 64);

    [Fact]
    public void OpenInvitationsEnrolAndUsedOrExpiredOnesDoNot()
    {
        var grants = new[]
        {
            new ShareGrant { EnrolmentKey = K('1'), ExpiresUtc = Now.AddDays(1) },
            new ShareGrant { EnrolmentKey = K('2'), ExpiresUtc = Now.AddDays(1), RedeemedUtc = Now.AddMinutes(-1) },
            new ShareGrant { EnrolmentKey = K('3'), ExpiresUtc = Now.AddMinutes(-1) },
            new ShareGrant { EnrolmentKey = null, ExpiresUtc = Now.AddDays(1) },
            new ShareGrant { EnrolmentKey = "nodekey:zz", ExpiresUtc = Now.AddDays(1) },
        };
        var devices = new[] { new DoorwayDevice { Key = K('d') }, new DoorwayDevice { Key = "garbage" } };
        var list = DoorwayAllowList.Compute(grants, devices, Now);
        Assert.Equal(new Dictionary<string, string> { [K('1')] = "enrol", [K('d')] = "guest" }, list);
    }

    [Fact]
    public void KeysAreValidatedAndNormalised()
    {
        Assert.Equal(K('a'), DoorwayDevices.NormalKey(" NODEKEY:" + new string('A', 64) + " "));
        Assert.Null(DoorwayDevices.NormalKey("nodekey:" + new string('0', 64))); // the zero key
        Assert.Null(DoorwayDevices.NormalKey("privkey:" + new string('a', 64)));
        Assert.Null(DoorwayDevices.NormalKey("nodekey:" + new string('a', 63)));
        Assert.Null(DoorwayDevices.NormalKey(null));
    }

    [Fact]
    public void AnAccountGetsAtMostFiveDevicesAndAKeyBelongsToOnePerson()
    {
        var store = new List<DoorwayDevice>();
        var devices = new DoorwayDevices(() => store.ToList(), s => { store.Clear(); store.AddRange(s); }, () => Now);
        var alex = Guid.NewGuid();
        for (var i = 0; i < DoorwayDevices.MaxPerAccount; i++)
        {
            Assert.Equal(AddDeviceOutcome.Added, devices.Add(alex, Guid.NewGuid(), K((char)('a' + i)), "phone").Outcome);
        }

        Assert.Equal(AddDeviceOutcome.TooMany, devices.Add(alex, Guid.NewGuid(), K('f'), "sixth").Outcome);
        Assert.Equal(AddDeviceOutcome.AlreadyAdmitted, devices.Add(alex, Guid.NewGuid(), K('a'), "phone again").Outcome);
        Assert.Equal(AddDeviceOutcome.InvalidKey, devices.Add(Guid.NewGuid(), Guid.NewGuid(), K('a'), "someone else").Outcome);
        Assert.Equal(1, devices.Remove(d => d.Key == K('b')));
        Assert.Equal(AddDeviceOutcome.Added, devices.Add(alex, Guid.NewGuid(), K('f'), "sixth, now fifth").Outcome);
    }

    [Fact]
    public void GrantsTakeAWellFormedUniqueEnrolmentKey()
    {
        var store = new List<ShareGrant>();
        var grants = new ShareGrants(() => store.ToList(), s => { store.Clear(); store.AddRange(s); }, () => Now);
        string Hash() => ShareGrants.HashOf(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)))!;
        var alex = Guid.NewGuid();
        Assert.NotNull(grants.Create(alex, Hash(), "Alex", Now.AddDays(1), K('e')));
        Assert.Null(grants.Create(alex, Hash(), "Alex", Now.AddDays(1), K('e')));          // the same key twice
        Assert.Null(grants.Create(alex, Hash(), "Alex", Now.AddDays(1), "nodekey:nope")); // not a key
        Assert.NotNull(grants.Create(alex, Hash(), "Alex", Now.AddDays(1)));              // no doorway: as before
        Assert.Equal(K('e'), grants.List().First().EnrolmentKey);
    }
}
