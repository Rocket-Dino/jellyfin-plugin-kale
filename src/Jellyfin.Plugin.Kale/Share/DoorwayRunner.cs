using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kale.Share;

/// <summary>Which kale-doorway build this server runs: <c>os-arch</c>, as <c>doorway/build.sh</c> names them.</summary>
public static class DoorwayPlatform
{
    /// <summary>This server's platform, or null when no doorway is built for it (FreeBSD, 32-bit x86, …).</summary>
    public static string? Current() => Name(
        OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsWindows() ? "windows" : null,
        RuntimeInformation.OSArchitecture);

    public static string? Name(string? os, Architecture arch)
    {
        var a = arch switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            Architecture.Arm when os == "linux" => "arm",
            _ => null,
        };
        return os is null || a is null ? null : $"{os}-{a}";
    }

    public static string FileName(string platform) =>
        "kale-doorway-" + platform + (platform.StartsWith("windows-", StringComparison.Ordinal) ? ".exe" : string.Empty);
}

/// <summary>
/// Whether a folder is on a filesystem mounted <c>noexec</c> (Linux), where the doorway can be saved but never
/// run: a Docker volume or NAS share mounted that way. Read from <c>/proc/self/mountinfo</c>.
/// </summary>
public static class MountInfo
{
    public static bool IsNoExec(string folder)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            return IsNoExec(File.ReadAllLines("/proc/self/mountinfo"), Path.GetFullPath(folder));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The mount whose mount point is the longest prefix of <paramref name="path"/> decides.</summary>
    public static bool IsNoExec(IEnumerable<string> mountinfo, string path)
    {
        string? best = null;
        var noexec = false;
        foreach (var line in mountinfo)
        {
            var f = line.Split(' ');
            if (f.Length < 6)
            {
                continue;
            }

            var point = f[4].Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal);
            var covers = point == "/" || path == point || path.StartsWith(point.TrimEnd('/') + "/", StringComparison.Ordinal);
            if (covers && (best is null || point.Length >= best.Length))
            {
                best = point;
                noexec = f[5].Split(',').Contains("noexec");
            }
        }

        return noexec;
    }
}

/// <summary>Getting the pinned binary: verified cache first, then the plugin package or a configured download.</summary>
public sealed class DoorwayBinary
{
    /// <summary>The largest file accepted from the download source (the builds are 15–20 MB).</summary>
    public const long MaxBytes = 100L * 1024 * 1024;

    private readonly string _folder;
    private readonly IReadOnlyDictionary<string, string> _pins;
    private readonly string _version;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    private readonly string? _package;

    public DoorwayBinary(string folder, IReadOnlyDictionary<string, string> pins, string version, HttpClient http, ILogger logger,
        string? package = null)
    {
        _folder = folder;
        _pins = pins;
        _version = version;
        _package = package;
        _http = http;
        _logger = logger;
    }

    /// <summary>Where this build's binary for the platform lives.</summary>
    public string PathFor(string platform) => Path.Combine(_folder, $"{_version}-{DoorwayPlatform.FileName(platform)}");

    /// <summary>The download URL: <c>{base}/{version}/kale-doorway-{platform}</c>.</summary>
    public string UrlFor(string downloadBase, string platform) =>
        downloadBase.TrimEnd('/') + "/" + Uri.EscapeDataString(_version) + "/" + DoorwayPlatform.FileName(platform);

    public static string Sha256Of(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    /// <summary>A runnable, verified binary's path, or the problem code that stops it.</summary>
    public async Task<(string? Path, string? Problem)> Prepare(string? platform, string? downloadBase, CancellationToken ct)
    {
        if (platform is null || !_pins.TryGetValue(platform, out var pin) || pin.Length != 64)
        {
            return (null, DoorwayProblem.UnsupportedPlatform);
        }

        Directory.CreateDirectory(_folder);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (MountInfo.IsNoExec(_folder))
        {
            return (null, DoorwayProblem.NoExec);
        }

        var path = PathFor(platform);
        if (File.Exists(path))
        {
            // Checked every time it is about to run, not only when it arrived: a file changed on disk is refused.
            var have = Sha256Of(path);
            if (string.Equals(have, pin, StringComparison.OrdinalIgnoreCase))
            {
                MakeRunnable(path);
                return (path, null);
            }

            _logger.LogWarning("Kale doorway: {File} has SHA-256 {Have}, not the pinned {Pin}; deleting it", Path.GetFileName(path), have, pin);
            File.Delete(path);
        }

        // Only the active plugin's private preview package can supply this file.
        // Never execute out of the plugin directory or trust a zip's mode bits.
        var bundled = _package is null ? null : Path.Combine(_package, DoorwayPlatform.FileName(platform));
        var fromPackage = File.Exists(bundled);
        if (!fromPackage && string.IsNullOrWhiteSpace(downloadBase))
        {
            return (null, Directory.Exists(_package) ? DoorwayProblem.UnsupportedPlatform : DoorwayProblem.NoSource);
        }

        var tmp = Path.Combine(_folder, $".download-{Guid.NewGuid():N}");
        try
        {
            using var resp = fromPackage ? null : await _http.GetAsync(
                UrlFor(downloadBase!, platform), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp != null && (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > MaxBytes))
            {
                _logger.LogWarning("Kale doorway: downloading {Platform} answered {Status}", platform, (int)resp.StatusCode);
                return (null, DoorwayProblem.DownloadFailed);
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (Stream body = resp == null ? File.OpenRead(bundled!) : await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[81920];
                long total = 0;
                int n;
                while ((n = await body.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > MaxBytes)
                    {
                        return (null, DoorwayProblem.DownloadFailed);
                    }

                    hash.AppendData(buf, 0, n);
                    await file.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }

            var got = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(got, pin, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Kale doorway: {Platform} has SHA-256 {Got}, not the pinned {Pin}: refused, not run", platform, got, pin);
                return (null, DoorwayProblem.HashMismatch);
            }

            MakeRunnable(tmp);
            File.Move(tmp, path, overwrite: true);
            _logger.LogInformation("Kale doorway: {Platform} binary installed and verified ({Sha})", platform, got);
            return (path, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Kale doorway: installation failed ({Error})", e.GetType().Name);
            return (null, fromPackage ? DoorwayProblem.CannotExecute : DoorwayProblem.DownloadFailed);
        }
        finally
        {
            try
            {
                File.Delete(tmp);
            }
            catch (IOException)
            {
            }
        }
    }

    private static void MakeRunnable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Remove every other version's binary (left by an earlier plugin build).</summary>
    public void RemoveOthers(string keep)
    {
        if (!Directory.Exists(_folder))
        {
            return;
        }

        foreach (var f in Directory.GetFiles(_folder, "*kale-doorway-*"))
        {
            if (!string.Equals(Path.GetFullPath(f), Path.GetFullPath(keep), StringComparison.Ordinal))
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}

/// <summary>Codes for why the doorway is not running. The app owns every word shown to a person.</summary>
public static class DoorwayProblem
{
    public const string UnsupportedPlatform = "unsupportedPlatform";
    public const string NoSource = "noSource";
    public const string DownloadFailed = "downloadFailed";
    public const string HashMismatch = "hashMismatch";
    public const string NoExec = "noexec";
    public const string CannotExecute = "cannotExecute";
    public const string RelayUnreachable = "relayUnreachable";
    public const string KeyFile = "keyFile";
    public const string NotReady = "notReady";
    public const string Exited = "exited";
}

/// <summary>The supervisor's states (<c>Process.State</c> in <c>GET /Kale/Share/Doorway</c>).</summary>
public static class DoorwayState
{
    /// <summary>Sharing through the doorway is off: nothing runs.</summary>
    public const string Off = "off";

    /// <summary>On, but the doorway may not run yet (a restart is needed, or guests would look local).</summary>
    public const string Waiting = "waiting";

    public const string Preparing = "preparing";

    public const string Starting = "starting";

    public const string Running = "running";

    /// <summary>It stopped or could not start; another attempt is scheduled (<c>NextAttemptUtc</c>).</summary>
    public const string Restarting = "restarting";

    /// <summary>It cannot run until something changes (<c>Problem</c> says what); it is retried now and then.</summary>
    public const string Failed = "failed";
}

/// <summary>One admitted key as the doorway last reported it.</summary>
public sealed record DoorwayPeer(string Key, string Role, string? Address, bool Connected, string? Path, int Conns);

/// <summary>The doorway process, as <c>GET /Kale/Share/Doorway</c> reports it. Codes only; never the address.</summary>
public sealed record DoorwayProcessStatus(
    string State,
    string? Problem,
    string? Platform,
    string Version,
    int Restarts,
    int? LastExitCode,
    DateTime? RunningSinceUtc,
    DateTime? NextAttemptUtc,
    int? RelayRegion,
    string? RelayCode,
    int Guests,
    int GuestsConnected,
    int EnrolmentKeys);

/// <summary>The doorway child process and its control channel (JSON lines on stdin/stdout, doorway/control.go).</summary>
public sealed class DoorwayChild : IDisposable
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly TaskCompletionSource<JsonElement> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ILogger _logger;
    private readonly Task _exited;
    private long _next;

    private DoorwayChild(Process process, ILogger logger)
    {
        _process = process;
        _logger = logger;
        _exited = process.WaitForExitAsync();
    }

    public int Pid => _process.Id;

    /// <summary>The first event the doorway sends: <c>ready</c>, or <c>error</c> with a code.</summary>
    public Task<JsonElement> FirstEvent => _first.Task;

    /// <summary>Completes when the process has exited (still valid after <see cref="Dispose"/>).</summary>
    public Task Exited => _exited;

    public int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    // kale#393: disabling UDP segmentation offload on the Linux sender restored
    // throughput on a long direct route. Scope this to the doorway process and
    // respect an operator's explicit override.
    internal static void ConfigureTransport(IDictionary<string, string?> environment, bool linux)
    {
        if (linux)
        {
            environment.TryAdd("TS_DEBUG_DISABLE_UDP_GSO", "1");
        }
    }

    /// <summary>Start it. Throws <see cref="Win32Exception"/> when the OS refuses to execute the file.</summary>
    public static DoorwayChild Start(string path, IEnumerable<string> args, ILogger logger)
    {
        var psi = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        ConfigureTransport(psi.Environment, OperatingSystem.IsLinux());
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Start();
        var child = new DoorwayChild(p, logger);
        _ = Task.Run(child.ReadStdout);
        _ = Task.Run(child.ReadStderr);
        return child;
    }

    private async Task ReadStdout()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                JsonElement msg;
                try
                {
                    msg = JsonDocument.Parse(line).RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }

                if (msg.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (msg.TryGetProperty("event", out _))
                {
                    _first.TrySetResult(msg);
                }
                else if (msg.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) && _pending.TryRemove(n, out var tcs))
                {
                    tcs.TrySetResult(msg);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            _first.TrySetException(new IOException("the doorway closed its output"));
            foreach (var p in _pending.Values)
            {
                p.TrySetException(new IOException("the doorway closed its output"));
            }
        }
    }

    private async Task ReadStderr()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                // The doorway never logs its address or keys (doorway/cmd/kale-doorway/main.go).
                if (line.Contains("level=ERROR", StringComparison.Ordinal) || line.Contains("level=WARN", StringComparison.Ordinal))
                {
                    _logger.LogWarning("kale-doorway: {Line}", line);
                }
                else
                {
                    _logger.LogDebug("kale-doorway: {Line}", line);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Send one request and wait for its answer; null on a timeout or a dead doorway.</summary>
    public async Task<JsonElement?> Request(Dictionary<string, object?> request, TimeSpan timeout, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _next);
        request["id"] = id;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _write.Release();
            }

            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Stop it: close its control channel (it stops by itself), then kill it if it hasn't.</summary>
    public async Task Stop(TimeSpan grace)
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                using var cts = new CancellationTokenSource(grace);
                try
                {
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or Win32Exception)
        {
        }
    }

    /// <summary>For tests: kill it outright, as a crash would.</summary>
    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        _write.Dispose();
        _process.Dispose();
    }
}

/// <summary>What the runner needs from Jellyfin and the plugin (all read fresh on each use).</summary>
public sealed class DoorwayRunnerOptions
{
    /// <summary>The doorway's folder: its binary, key file (a secret, 0600) and guest addresses.</summary>
    public required string Folder { get; init; }

    public required string? Platform { get; init; }

    public required IReadOnlyDictionary<string, string> Pins { get; init; }

    public required string Version { get; init; }

    /// <summary>Where binaries are downloaded from; null or empty = nowhere (only a verified copy already there runs).</summary>
    public required Func<string?> DownloadBase { get; init; }

    /// <summary>Sharing through the doorway is turned on.</summary>
    public required Func<bool> Enabled { get; init; }

    /// <summary>The doorway may run now (<see cref="DoorwayStatus.CanStart"/>): Jellyfin trusts it and guests are remote.</summary>
    public required Func<bool> CanStart { get; init; }

    /// <summary>The doorway's arguments besides --key and --state.</summary>
    public required Func<IReadOnlyList<string>> Arguments { get; init; }

    /// <summary>The whole allow list: key -> "guest" or "enrol".</summary>
    public required Func<Dictionary<string, string>> AllowList { get; init; }

    public HttpMessageHandler? Http { get; init; }

    /// <summary>Waits before restarting after successive failures; the last repeats.</summary>
    public TimeSpan[] Backoff { get; init; } =
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5),
    };

    /// <summary>A failure that only a change can fix (no source, noexec, a bad hash) is retried this often.</summary>
    public TimeSpan ProblemRetry { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Running this long counts as healthy: the next failure starts the backoff again.</summary>
    public TimeSpan HealthyAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often a running doorway's allow list and status are refreshed without a change.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Runs and supervises kale-doorway (kale#372, kale#373): gets the pinned binary, starts it only while it may
/// run, keeps its allow list in step with the grants and devices, restarts it with backoff when it dies, and
/// stops it when sharing goes off. Independent of Jellyfin, so it can be tested with a stand-in binary.
/// </summary>
public sealed class DoorwayRunner : IDisposable
{
    private readonly DoorwayRunnerOptions _o;
    private readonly ILogger _logger;
    private readonly DoorwayBinary _binary;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _poke = new(0);
    private readonly object _gate = new();

    private DoorwayChild? _child;
    private string _state = DoorwayState.Off;
    private string? _problem;
    private int _restarts;
    private int _failures;
    private int? _lastExit;
    private DateTime? _runningSince;
    private DateTime? _nextAttempt;
    private int? _relayRegion;
    private string? _relayCode;
    private string? _address;
    private IReadOnlyList<DoorwayPeer> _peers = Array.Empty<DoorwayPeer>();

    public DoorwayRunner(DoorwayRunnerOptions options, ILogger logger)
    {
        _o = options;
        _logger = logger;
        _http = options.Http is null ? new HttpClient() : new HttpClient(options.Http, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(5);
        var location = Path.GetDirectoryName(typeof(DoorwayRunner).Assembly.Location);
        var package = string.IsNullOrEmpty(location) ? null : Path.Combine(location, "kale-share");
        _binary = new DoorwayBinary(options.Folder, options.Pins, options.Version, _http, logger, package);
    }

    public string KeyPath => Path.Combine(_o.Folder, "doorway.key.json");

    public string StatePath => Path.Combine(_o.Folder, "guests.json");

    /// <summary>For tests: the running child.</summary>
    internal DoorwayChild? Child
    {
        get
        {
            lock (_gate)
            {
                return _child;
            }
        }
    }

    /// <summary>Something changed (sharing on or off, a grant, a device): look again now.</summary>
    public void Poke()
    {
        if (_poke.CurrentCount == 0)
        {
            _poke.Release();
        }
    }

    public DoorwayProcessStatus Snapshot()
    {
        lock (_gate)
        {
            return new DoorwayProcessStatus(_state, _problem, _o.Platform, _o.Version, _restarts, _lastExit, _runningSince, _nextAttempt,
                _relayRegion, _relayCode,
                _peers.Count(p => p.Role == DoorwayAllowList.Guest),
                _peers.Count(p => p.Role == DoorwayAllowList.Guest && p.Connected),
                _peers.Count(p => p.Role == DoorwayAllowList.Enrol));
        }
    }

    public IReadOnlyList<DoorwayPeer> Peers()
    {
        lock (_gate)
        {
            return _peers;
        }
    }

    /// <summary>The doorway's tc… address while it runs: a BEARER SECRET, for the admin's app only. Never logged.</summary>
    public string? Address()
    {
        lock (_gate)
        {
            return _state == DoorwayState.Running ? _address : null;
        }
    }

    private void Set(string state, string? problem = null, DateTime? next = null)
    {
        lock (_gate)
        {
            if (_state != state || _problem != problem)
            {
                _logger.LogInformation("Kale doorway: {State}{Problem}", state, problem is null ? string.Empty : " (" + problem + ")");
            }

            _state = state;
            _problem = problem;
            _nextAttempt = next;
            if (state != DoorwayState.Running)
            {
                _runningSince = null;
                _address = null;
                _relayRegion = null;
                _relayCode = null;
                _peers = Array.Empty<DoorwayPeer>();
            }
        }
    }

    private TimeSpan BackoffFor(int failures) => _o.Backoff[Math.Clamp(failures - 1, 0, _o.Backoff.Length - 1)];

    private async Task WaitPoke(TimeSpan max, CancellationToken ct)
    {
        try
        {
            await _poke.WaitAsync(max < TimeSpan.Zero ? TimeSpan.Zero : max, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The supervision loop, until <paramref name="ct"/> is cancelled. Stops the doorway on the way out.</summary>
    public async Task Run(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_o.Enabled() || !_o.CanStart())
                {
                    await StopChild().ConfigureAwait(false);
                    _failures = 0;
                    Set(_o.Enabled() ? DoorwayState.Waiting : DoorwayState.Off);
                    await WaitPoke(_o.Tick, ct).ConfigureAwait(false);
                    continue;
                }

                if (Child is null)
                {
                    var wait = (_nextAttempt ?? DateTime.MinValue) - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        await WaitPoke(wait < _o.Tick ? wait : _o.Tick, ct).ConfigureAwait(false);
                        continue;
                    }

                    await StartChild(ct).ConfigureAwait(false);
                    continue;
                }

                var child = Child!;
                var poked = _poke.WaitAsync(_o.Tick, ct);
                await Task.WhenAny(child.Exited, poked).ConfigureAwait(false);
                if (child.Exited.IsCompleted)
                {
                    OnExit(child);
                    continue;
                }

                if (_o.Enabled() && _o.CanStart())
                {
                    await Sync(child, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await StopChild().ConfigureAwait(false);
            Set(DoorwayState.Off);
        }
    }

    private async Task StartChild(CancellationToken ct)
    {
        Set(DoorwayState.Preparing);
        var (path, problem) = await _binary.Prepare(_o.Platform, _o.DownloadBase(), ct).ConfigureAwait(false);
        if (path is null)
        {
            Fail(problem!, permanent: problem is not DoorwayProblem.DownloadFailed);
            return;
        }

        _binary.RemoveOthers(keep: path);
        var args = new List<string> { "--key", KeyPath, "--state", StatePath };
        args.AddRange(_o.Arguments());
        Set(DoorwayState.Starting);
        DoorwayChild child;
        try
        {
            child = DoorwayChild.Start(path, args, _logger);
        }
        catch (Win32Exception e)
        {
            // EACCES (13) from a filesystem that won't execute, or no exec bit possible; anything else the same.
            _logger.LogWarning("Kale doorway: the system would not run {File}: {Message}", Path.GetFileName(path), e.Message);
            Fail(e.NativeErrorCode == 13 ? DoorwayProblem.NoExec : DoorwayProblem.CannotExecute, permanent: true);
            return;
        }

        JsonElement first;
        try
        {
            first = await child.FirstEvent.WaitAsync(_o.ReadyTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down (or uninstalling) while it starts: it is not yet ours to stop later, so stop it now.
            await child.Stop(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            child.Dispose();
            throw;
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            _lastExit = child.ExitCode;
            await child.Stop(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            child.Dispose();
            Fail(DoorwayProblem.NotReady, permanent: false);
            return;
        }

        if (!(first.TryGetProperty("event", out var ev) && ev.GetString() == "ready"))
        {
            var code = first.TryGetProperty("code", out var c) ? c.GetString() : null;
            await child.Stop(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            _lastExit = child.ExitCode;
            child.Dispose();
            Fail(code == "keyFile" ? DoorwayProblem.KeyFile : code == "relayUnreachable" ? DoorwayProblem.RelayUnreachable : DoorwayProblem.NotReady,
                permanent: false);
            return;
        }

        var address = await child.Request(new() { ["op"] = "address" }, _o.RequestTimeout, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _child = child;
            _state = DoorwayState.Running;
            _problem = null;
            _nextAttempt = null;
            _runningSince = DateTime.UtcNow;
            if (first.TryGetProperty("relay", out var relay))
            {
                _relayRegion = relay.TryGetProperty("id", out var id) && id.TryGetInt32(out var n) ? n : null;
                _relayCode = relay.TryGetProperty("code", out var rc) ? rc.GetString() : null;
            }

            _address = address is { } a && a.TryGetProperty("address", out var ad) ? ad.GetString() : null;
        }

        _logger.LogInformation("Kale doorway: running (pid {Pid}, relay {Relay})", child.Pid, _relayCode);
        await Sync(child, ct).ConfigureAwait(false);
    }

    private void Fail(string problem, bool permanent)
    {
        _failures++;
        var next = DateTime.UtcNow + (permanent ? _o.ProblemRetry : BackoffFor(_failures));
        Set(permanent ? DoorwayState.Failed : DoorwayState.Restarting, problem, next);
    }

    private void OnExit(DoorwayChild child)
    {
        DateTime? since;
        lock (_gate)
        {
            since = _runningSince;
            _child = null;
            _lastExit = child.ExitCode;
            _restarts++;
            // In the same step as dropping the child: no status may say "running" with nothing running.
            _state = DoorwayState.Restarting;
            _problem = DoorwayProblem.Exited;
        }

        if (since is { } s && DateTime.UtcNow - s >= _o.HealthyAfter)
        {
            _failures = 0;
        }

        _logger.LogWarning("Kale doorway: exited with code {Code}; restarting", _lastExit);
        child.Dispose();
        Fail(DoorwayProblem.Exited, permanent: false);
    }

    /// <summary>Send the whole allow list now and refresh the status. False when the doorway isn't running.</summary>
    public async Task<bool> SyncNow(CancellationToken ct = default)
    {
        var child = Child;
        return child is not null && await Sync(child, ct).ConfigureAwait(false);
    }

    private async Task<bool> Sync(DoorwayChild child, CancellationToken ct)
    {
        var keys = _o.AllowList();
        var answer = await child.Request(new() { ["op"] = "sync", ["keys"] = keys }, _o.RequestTimeout, ct).ConfigureAwait(false);
        if (answer is not { } a || !a.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            return false;
        }

        await RefreshStatus(child, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Read the running doorway's peers now (the status and device list call this; a sync does too).</summary>
    public async Task Refresh(TimeSpan timeout)
    {
        var child = Child;
        if (child is not null)
        {
            using var cts = new CancellationTokenSource(timeout);
            await RefreshStatus(child, cts.Token).ConfigureAwait(false);
        }
    }

    private async Task RefreshStatus(DoorwayChild child, CancellationToken ct)
    {
        var status = await child.Request(new() { ["op"] = "status" }, _o.RequestTimeout, ct).ConfigureAwait(false);
        // An empty allow list arrives as null (a nil slice in doorway 0.1.x), and that is an answer: nobody is
        // admitted. A failed or malformed one is not, and keeps the last known list (kale#394).
        if (status is { } st && st.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && st.TryGetProperty("peers", out var peers) && peers.ValueKind is JsonValueKind.Array or JsonValueKind.Null)
        {
            var list = peers.ValueKind == JsonValueKind.Null ? new List<DoorwayPeer>() : peers.EnumerateArray().Select(p => new DoorwayPeer(
                p.GetProperty("key").GetString() ?? string.Empty,
                p.GetProperty("role").GetString() ?? string.Empty,
                p.TryGetProperty("address", out var ad) ? ad.GetString() : null,
                p.TryGetProperty("connected", out var c) && c.GetBoolean(),
                p.TryGetProperty("path", out var pa) ? pa.GetString() : null,
                p.TryGetProperty("conns", out var n) && n.TryGetInt32(out var nn) ? nn : 0)).ToList();
            lock (_gate)
            {
                if (_child == child)
                {
                    _peers = list;
                }
            }
        }
    }

    private async Task StopChild()
    {
        DoorwayChild? child;
        lock (_gate)
        {
            child = _child;
            _child = null;
        }

        if (child is not null)
        {
            await child.Stop(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            child.Dispose();
            _logger.LogInformation("Kale doorway: stopped");
        }
    }

    /// <summary>Uninstalling: stop it and delete its folder, key and binary included (the key is a secret).</summary>
    public void DeleteEverything()
    {
        StopChild().GetAwaiter().GetResult();
        try
        {
            if (Directory.Exists(_o.Folder))
            {
                Directory.Delete(_o.Folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Kale doorway: could not delete {Folder}: {Message}", _o.Folder, e.Message);
        }
    }

    public void Dispose()
    {
        _poke.Dispose();
        _http.Dispose();
    }
}
