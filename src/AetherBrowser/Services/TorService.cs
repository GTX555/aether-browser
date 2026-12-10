using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AetherBrowser.Services;

public enum TorConnectionState
{
    Stopped,
    Downloading,
    Bootstrapping,
    Connected,
    Error
}

public sealed record TorStatusSnapshot(
    TorConnectionState State,
    int ProgressPercent,
    string Message,
    int SocksPort,
    string? ErrorDetail = null);

/// <summary>
/// Manages the official open-source Tor daemon (tor.exe) on-demand exclusively for Incognito windows.
/// Zero background processes or RAM overhead during normal browsing; stops cleanly when the last Incognito window closes.
/// </summary>
public sealed class TorService : IDisposable
{
    private const string FallbackBundleUrl = "https://dist.torproject.org/torbrowser/16.0.4/tor-expert-bundle-windows-x86_64-16.0.4.tar.gz";
    private const string TorBrowserIndexUrl = "https://dist.torproject.org/torbrowser/";

    private static readonly Regex BootstrapRegex = new(@"Bootstrapped\s+(\d+)%\s*\(([^)]*)\)", RegexOptions.Compiled);
    private static readonly Regex VersionDirRegex = new(@"href=""(\d+\.\d+(?:\.\d+)?)/""", RegexOptions.Compiled);
    private static readonly Regex BundleFileRegex = new(@"tor-expert-bundle-windows-x86_64-[^""]+\.tar\.gz", RegexOptions.Compiled);

    private readonly string _torRootDir;
    private readonly string _torDataDir;
    private readonly object _lock = new();

    private Process? _torProcess;
    private CancellationTokenSource? _startCts;
    private TaskCompletionSource<bool>? _readyTcs;
    private int _incognitoRefCount;
    private int _socksPort;
    private int _controlPort;
    private bool _disposed;

    public TorStatusSnapshot Status { get; private set; } =
        new(TorConnectionState.Stopped, 0, "Tor inactive", 0);

    public int SocksPort => _socksPort;
    public bool IsConnected => Status.State == TorConnectionState.Connected && _torProcess is { HasExited: false };

    public event Action<TorStatusSnapshot>? StatusChanged;

    public TorService(string dataDirectory)
    {
        _torRootDir = Path.Combine(dataDirectory, "Tor");
        _torDataDir = Path.Combine(_torRootDir, "Data");
        Directory.CreateDirectory(_torRootDir);
    }

    /// <summary>
    /// Reserves the loopback SOCKS5 port before an Incognito RequestContext is constructed
    /// so CEF can lock onto socks5://127.0.0.1:port immediately (fail-closed, zero IP leak).
    /// </summary>
    public int EnsurePortsReserved()
    {
        lock (_lock)
        {
            if (_socksPort <= 0)
                _socksPort = PickFreeLoopbackPort(9155);
            if (_controlPort <= 0)
                _controlPort = PickFreeLoopbackPort(_socksPort + 1);
            return _socksPort;
        }
    }

    /// <summary>
    /// Called when an Incognito window opens with Tor enabled. Starts Tor if not already running.
    /// </summary>
    public void AcquireAndStart()
    {
        bool shouldStart = false;
        lock (_lock)
        {
            _incognitoRefCount++;
            EnsurePortsReserved();
            if (Status.State is TorConnectionState.Stopped or TorConnectionState.Error)
            {
                _startCts?.Cancel();
                _startCts?.Dispose();
                _startCts = new CancellationTokenSource();
                _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                shouldStart = true;
            }
        }

        if (shouldStart)
            _ = StartInternalAsync(_startCts!.Token);
    }

    /// <summary>
    /// Called when an Incognito window closes. Stops tor.exe once no Incognito windows remain.
    /// </summary>
    public void Release()
    {
        bool shouldStop = false;
        lock (_lock)
        {
            _incognitoRefCount = Math.Max(0, _incognitoRefCount - 1);
            if (_incognitoRefCount == 0)
                shouldStop = true;
        }

        if (shouldStop)
            Stop();
    }

    /// <summary>
    /// Retries starting Tor if previously stopped or failed.
    /// </summary>
    public void RetryStart()
    {
        lock (_lock)
        {
            EnsurePortsReserved();
            _startCts?.Cancel();
            _startCts?.Dispose();
            _startCts = new CancellationTokenSource();
            _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = StartInternalAsync(_startCts!.Token);
    }

    /// <summary>
    /// Waits until Tor reaches 100% Bootstrapped (or fails/times out), so initial Incognito navigations never fail prematurely.
    /// </summary>
    public async Task<bool> WaitUntilConnectedAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (IsConnected) return true;

        Task<bool>? waitTask;
        lock (_lock)
        {
            if (IsConnected) return true;
            if (Status.State == TorConnectionState.Error || Status.State == TorConnectionState.Stopped)
                return false;
            waitTask = _readyTcs?.Task;
        }

        if (waitTask is null) return IsConnected;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            var done = await Task.WhenAny(waitTask, Task.Delay(Timeout.Infinite, linked.Token));
            return done == waitTask && await waitTask;
        }
        catch
        {
            return IsConnected;
        }
    }

    /// <summary>
    /// Requests a fresh Tor exit circuit (new anonymous IP) over Tor's loopback ControlPort.
    /// </summary>
    public async Task<(bool Ok, string Message)> RequestNewCircuitAsync()
    {
        if (!IsConnected || _controlPort <= 0)
            return (false, "Tor is not connected yet.");

        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback, _controlPort, cts.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            await writer.WriteLineAsync("AUTHENTICATE \"\"");
            var authResp = await reader.ReadLineAsync(cts.Token);
            if (authResp is null || !authResp.StartsWith("250", StringComparison.Ordinal))
                return (false, "Tor control authentication failed.");

            await writer.WriteLineAsync("SIGNAL NEWNYM");
            var nymResp = await reader.ReadLineAsync(cts.Token);
            await writer.WriteLineAsync("QUIT");

            if (nymResp is not null && nymResp.StartsWith("250", StringComparison.Ordinal))
                return (true, "New Tor circuit requested — reload page to use new exit IP.");

            return (false, $"Tor returned: {nymResp}");
        }
        catch (Exception ex)
        {
            return (false, $"Could not rotate Tor circuit: {ex.Message}");
        }
    }

    public void Stop()
    {
        Process? proc;
        lock (_lock)
        {
            _startCts?.Cancel();
            _startCts?.Dispose();
            _startCts = null;

            _readyTcs?.TrySetResult(false);
            _readyTcs = null;

            proc = _torProcess;
            _torProcess = null;
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }

        UpdateStatus(TorConnectionState.Stopped, 0, "Tor inactive");
    }

    private async Task StartInternalAsync(CancellationToken ct)
    {
        try
        {
            var torExe = FindExistingTorExe();
            if (string.IsNullOrEmpty(torExe))
            {
                UpdateStatus(TorConnectionState.Downloading, 0, "Downloading open-source Tor daemon (one-time)...");
                torExe = await DownloadAndExtractTorAsync(ct);
            }

            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(torExe) || !File.Exists(torExe))
                throw new FileNotFoundException("Tor executable could not be located after download.");

            Directory.CreateDirectory(_torDataDir);
            UpdateStatus(TorConnectionState.Bootstrapping, 5, "Starting Tor onion router...");

            var args = new StringBuilder();
            args.Append($"--SocksPort 127.0.0.1:{_socksPort} ");
            args.Append($"--ControlPort 127.0.0.1:{_controlPort} ");
            args.Append("--CookieAuthentication 0 ");
            args.Append($"--DataDirectory \"{_torDataDir}\" ");
            args.Append("--AvoidDiskWrites 1 ");

            var geoip = Path.Combine(_torRootDir, "data", "geoip");
            var geoip6 = Path.Combine(_torRootDir, "data", "geoip6");
            if (File.Exists(geoip)) args.Append($"--GeoIPFile \"{geoip}\" ");
            if (File.Exists(geoip6)) args.Append($"--GeoIPv6File \"{geoip6}\" ");

            var psi = new ProcessStartInfo
            {
                FileName = torExe,
                Arguments = args.ToString(),
                WorkingDirectory = Path.GetDirectoryName(torExe) ?? _torRootDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => OnTorLogLine(e.Data);
            proc.ErrorDataReceived += (_, e) => OnTorLogLine(e.Data);
            proc.Exited += (_, _) =>
            {
                bool wasExpected;
                lock (_lock)
                {
                    wasExpected = _torProcess != proc;
                    if (!wasExpected) _torProcess = null;
                }
                if (!wasExpected && !_disposed)
                {
                    _readyTcs?.TrySetResult(false);
                    UpdateStatus(TorConnectionState.Error, 0, "Tor process exited unexpectedly", "Process exited");
                }
            };

            lock (_lock)
            {
                if (ct.IsCancellationRequested || _incognitoRefCount <= 0)
                    return;
                _torProcess = proc;
            }

            if (!proc.Start())
                throw new InvalidOperationException("Failed to start tor.exe.");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }
        catch (OperationCanceledException)
        {
            // Stopped cleanly while starting
        }
        catch (Exception ex)
        {
            _readyTcs?.TrySetResult(false);
            UpdateStatus(TorConnectionState.Error, 0, $"Tor failed: {ex.Message}", ex.Message);
        }
    }

    private void OnTorLogLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        var m = BootstrapRegex.Match(line);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var pct))
        {
            var stage = m.Groups[2].Value.Trim();
            if (pct >= 100)
            {
                UpdateStatus(TorConnectionState.Connected, 100, "Connected to Tor Network");
                _readyTcs?.TrySetResult(true);
            }
            else
            {
                var msg = string.IsNullOrEmpty(stage)
                    ? $"Connecting to Tor ({pct}%)..."
                    : $"Tor {pct}% — {stage}";
                UpdateStatus(TorConnectionState.Bootstrapping, pct, msg);
            }
        }
    }

    private string? FindExistingTorExe()
    {
        var candidates = new[]
        {
            Path.Combine(_torRootDir, "tor", "tor.exe"),
            Path.Combine(AppContext.BaseDirectory, "tor", "tor.exe"),
            Path.Combine(AppContext.BaseDirectory, "Tor", "tor", "tor.exe")
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    private async Task<string> DownloadAndExtractTorAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"AetherBrowser/{UpdateService.CurrentVersion}");

        var bundleUrl = await ResolveLatestExpertBundleUrlAsync(http, ct) ?? FallbackBundleUrl;
        var tempTarGz = Path.Combine(_torRootDir, "tor-expert-bundle.tar.gz.tmp");

        try
        {
            using (var resp = await http.GetAsync(bundleUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? -1L;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = File.Create(tempTarGz);

                var buffer = new byte[65536];
                long readTotal = 0;
                int lastPct = -1;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (total > 0)
                    {
                        var pct = (int)Math.Clamp((readTotal * 100L) / total, 0, 99);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            UpdateStatus(TorConnectionState.Downloading, pct, $"Downloading Tor Engine ({pct}%)...");
                        }
                    }
                }
            }

            UpdateStatus(TorConnectionState.Downloading, 99, "Extracting Tor Engine...");

            await using (var fs = File.OpenRead(tempTarGz))
            await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            using (var tar = new TarReader(gz))
            {
                TarEntry? entry;
                while ((entry = await tar.GetNextEntryAsync(copyData: false, ct)) is not null)
                {
                    if (entry.EntryType != TarEntryType.RegularFile)
                        continue;

                    var norm = entry.Name.Replace('\\', '/').TrimStart('.', '/');
                    // Extract strictly tor.exe + geoip/geoip6 data files (skip docs & unused binaries -> keeps footprint minimal!)
                    bool want = norm.Equals("tor/tor.exe", StringComparison.OrdinalIgnoreCase) ||
                                norm.Equals("data/geoip", StringComparison.OrdinalIgnoreCase) ||
                                norm.Equals("data/geoip6", StringComparison.OrdinalIgnoreCase) ||
                                (norm.StartsWith("tor/", StringComparison.OrdinalIgnoreCase) &&
                                 norm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                    if (!want)
                        continue;

                    var destPath = Path.GetFullPath(Path.Combine(_torRootDir, norm.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destPath.StartsWith(Path.GetFullPath(_torRootDir), StringComparison.OrdinalIgnoreCase))
                        continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    await entry.ExtractToFileAsync(destPath, overwrite: true, ct);
                }
            }

            return Path.Combine(_torRootDir, "tor", "tor.exe");
        }
        finally
        {
            try { if (File.Exists(tempTarGz)) File.Delete(tempTarGz); } catch { }
        }
    }

    private static async Task<string?> ResolveLatestExpertBundleUrlAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            var indexHtml = await http.GetStringAsync(TorBrowserIndexUrl, ct);
            var versions = VersionDirRegex.Matches(indexHtml)
                .Select(m => m.Groups[1].Value)
                .Where(v => Version.TryParse(v, out _))
                .OrderByDescending(v => Version.Parse(v))
                .Take(4)
                .ToList();

            foreach (var v in versions)
            {
                try
                {
                    var dirUrl = $"{TorBrowserIndexUrl}{v}/";
                    var dirHtml = await http.GetStringAsync(dirUrl, ct);
                    var m = BundleFileRegex.Match(dirHtml);
                    if (m.Success)
                        return dirUrl + m.Value;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static int PickFreeLoopbackPort(int preferred)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, preferred);
            listener.Start();
            listener.Stop();
            return preferred;
        }
        catch
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    private void UpdateStatus(TorConnectionState state, int percent, string message, string? error = null)
    {
        var snap = new TorStatusSnapshot(state, percent, message, _socksPort, error);
        Status = snap;
        StatusChanged?.Invoke(snap);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
