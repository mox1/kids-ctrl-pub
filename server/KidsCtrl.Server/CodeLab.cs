using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KidsCtrl.Server.Storage;

namespace KidsCtrl.Server;

/// <summary>
/// Exit is null when this server stopped the Run after <see cref="ServerOptions.CodeRunLimit"/>. Seconds include the
/// waits for the child's typing.
/// </summary>
public sealed record CodeRunEnd(int? Exit, bool TimedOut, double Seconds);

/// <summary>
/// For Settings › AI. <see cref="Where"/> is null without --code-lab, <see cref="Checked"/> before the first check, and
/// <see cref="Error"/> when it answered.
/// </summary>
public sealed record CodeLabHealth(string? Where, DateTimeOffset? Checked, string? Runtime, int? MaxRuns, string? Error);

/// <summary>
/// The Code Lab's Run button. The child's program runs on the Code Lab server (codelab-server/, named by --code-lab), in
/// a new gVisor sandbox for each Run, never on this host. The answer is a stream of frames: output and errors as they
/// come, then the exit code. Each typed line goes in a request of its own. Closing the stream stops the sandbox. The
/// sandbox has no network. For a missing import, one sandbox with network first installs the packages from PyPI into a
/// folder that later sandboxes read. Every 5 minutes it checks the server's /health.
/// </summary>
public sealed class CodeLab : BackgroundService
{
    public const int MaxProgram = 12_000, MaxInput = 1_000, MaxOutput = 6_000;
    /// <summary>The log says why.</summary>
    public const string NotSetUp = "This server can't run programs right now. Ask a parent to look at the server's log.";
    /// <summary>The Code Lab server runs as many programs as it can, or this PC already runs one.</summary>
    public const string Busy = "The Code Lab is busy with other programs right now. Wait a minute, then press Run again.",
        OwnRunning = "Your program is still running. Wait for it, or press Stop.",
        OtherRunning = "Someone else on this PC is running a program right now. Wait until it ends, then press Run again.";
    /// <summary>kc-run.py's exit code for "packages are missing", and the most text of one stream that a Run shows.</summary>
    const int NeedsPackages = 5, MaxShown = 20_000;
    /// <summary>The last frame of a Run.</summary>
    const byte ExitFrame = 3;
    static readonly TimeSpan InstallLimit = TimeSpan.FromMinutes(6), CheckEvery = TimeSpan.FromMinutes(5), CheckLimit = TimeSpan.FromSeconds(10);

    /// <summary>PC → the account whose Run it is.</summary>
    readonly ConcurrentDictionary<string, string> _running = new();
    readonly SemaphoreSlim _install = new(1, 1);
    /// <summary>With its token in each request. Null without --code-lab.</summary>
    readonly HttpClient? _lab;
    /// <summary>Without the token, for the log.</summary>
    readonly string _where = "";
    readonly ServerOptions _options;
    readonly ILogger<CodeLab> _log;

    public CodeLabHealth Health { get; private set; } = new(null, null, null, null, null);

    public CodeLab(ServerOptions options, ILogger<CodeLab> log)
    {
        _options = options;
        _log = log;
        if (options.CodeLabUrl is not { } url) return;
        var address = new UriBuilder(url) { UserName = "", Password = "" };
        if (!address.Path.EndsWith('/')) address.Path += "/";
        _where = address.Uri.ToString();
        Health = new(_where, null, null, null, null);
        _lab = new HttpClient(options.CodeLabHandler ?? new SocketsHttpHandler(), disposeHandler: options.CodeLabHandler is null)
            { BaseAddress = address.Uri, Timeout = Timeout.InfiniteTimeSpan };
        _lab.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(url.UserInfo))));
    }

    /// <summary>
    /// Unix line ends, and no control characters but tabs. Null when it is empty, too long or has other control characters.
    /// </summary>
    public static string? Clean(string? text, int max)
    {
        text = text?.ReplaceLineEndings("\n");
        if (string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) return null;
        return text;
    }

    /// <summary>
    /// Runs a <see cref="Clean"/> program: <paramref name="output"/> gets its output (false) and errors (true) as they come,
    /// and each line from <paramref name="input"/> goes to its input. One Run at a time per PC, not per account, because a
    /// PC can name any account. The Code Lab server limits Runs at once. A Run over either limit is refused at once.
    /// </summary>
    public async Task<CodeRunEnd> RunAsync(ChatAccount who, string program, ChannelReader<string> input, Func<string, bool, Task> output, CancellationToken ct)
    {
        if (_lab is null)
        {
            _log.LogWarning("Code Lab: a child pressed Run, but this server has no Code Lab server (--code-lab).");
            throw new AdminException(503, NotSetUp);
        }
        var account = who.UserSid.ToUpperInvariant();
        if (!_running.TryAdd(who.DeviceId, account))
            throw AdminException.Conflict(_running.TryGetValue(who.DeviceId, out var other) && other != account ? OtherRunning : OwnRunning);
        var watch = Stopwatch.StartNew();
        try
        {
            var exit = await VmAsync("run", program, input, output, ct);
            if (exit == NeedsPackages)
            {
                // The child sees pip's progress lines. pip's own errors go to the log.
                var got = new StringBuilder();
                var errors = new StringBuilder();
                int? installed;
                await _install.WaitAsync(ct);
                try
                {
                    installed = await VmAsync("install", program, null, async (text, error) =>
                    {
                        (error ? errors : got).Append(text);
                        if (!error) await output(text, false);
                    }, ct);
                }
                finally { _install.Release(); }
                foreach (var line in got.ToString().Split('\n').Where(l => l.StartsWith("\x1eGot ")))
                    _log.LogInformation("Code Lab: {Line} (for {Account})", line[1..], who.UserName);
                if (installed != 0) _log.LogWarning("Code Lab: the install of a program's packages ended with {Exit}: {Errors}", installed, errors);
                exit = await VmAsync("run-anyway", program, input, output, ct);
            }
            // 137: killed, which in a sandbox means its memory ran out. 152: its processor time ran out.
            if (exit == 137) await output("\n\x1eYour program used too much memory, so it was stopped.\n", false);
            if (exit == 152) await output("\n\x1eYour program calculated for too long, so it was stopped.\n", false);
            _log.LogDebug("Code Lab: ran a program for {Account} in {Seconds:0.0} s, exit {Exit}", who.UserName, watch.Elapsed.TotalSeconds, exit);
            return new CodeRunEnd(exit, exit is null, Math.Round(watch.Elapsed.TotalSeconds, 1));
        }
        catch (LabException ex) when (ex.Status == 503)
        {
            throw new AdminException(503, Busy);
        }
        catch (LabException ex)
        {
            _log.LogWarning("Code Lab: the Code Lab server at {Where} refused a Run ({Status}): {Message}", _where, ex.Status, ex.Message);
            throw new AdminException(503, NotSetUp);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
        {
            _log.LogWarning("Code Lab: can't reach the Code Lab server at {Where}: {Error}", _where, ex.InnerException?.Message ?? ex.Message);
            throw new AdminException(503, NotSetUp);
        }
        finally
        {
            _running.TryRemove(who.DeviceId, out _);
        }
    }

    /// <summary>For the start-up lines.</summary>
    public async Task<string> StatusAsync(CancellationToken ct)
    {
        if (_lab is null) return "off (no --code-lab, so Run tells the child to ask a parent)";
        var health = await CheckAsync(ct);
        return health.Error is null ? $"{_where}, {health.Runtime}, {health.MaxRuns} programs at once"
            : $"WARNING: the Code Lab server at {_where} does not answer: {health.Error}";
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_lab is null) return;
        using var timer = new PeriodicTimer(CheckEvery);
        do await CheckAsync(ct); while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>
    /// Asks /health (at most <see cref="CheckLimit"/>) and keeps the answer in <see cref="Health"/>. Logs a line when the
    /// answer turns from good to bad or back.
    /// </summary>
    public async Task<CodeLabHealth> CheckAsync(CancellationToken ct)
    {
        if (_lab is null) return Health;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CheckLimit);
        CodeLabHealth now;
        try
        {
            var answer = JsonNode.Parse(await _lab.GetStringAsync("health", limit.Token));
            now = new(_where, DateTimeOffset.UtcNow, answer?["runtime"]?.ToString(), answer?["maxRuns"]?.GetValue<int>(), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            now = new(_where, DateTimeOffset.UtcNow, null, null, ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "It refused the token in --code-lab.",
                OperationCanceledException => $"No answer within {CheckLimit.TotalSeconds:0} s.",
                _ => ex.InnerException?.Message ?? ex.Message,
            });
        }
        if (Health.Checked is not null && (Health.Error is null) != (now.Error is null))
        {
            if (now.Error is null) _log.LogInformation("Code Lab: the Code Lab server at {Where} answers again: {Runtime}", _where, now.Runtime);
            else _log.LogWarning("Code Lab: the Code Lab server at {Where} does not answer: {Error}", _where, now.Error);
        }
        return Health = now;
    }

    /// <summary>
    /// One sandbox of a Run, in kc-run.py's mode (run, install or run-anyway). The exit code is null when the sandbox
    /// outlived its time limit and was stopped.
    /// </summary>
    async Task<int?> VmAsync(string mode, string program, ChannelReader<string>? input, Func<string, bool, Task> output, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(mode == "install" ? InstallLimit : _options.CodeRunLimit);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"runs/{id}?mode={mode}") { Content = new StringContent(program, Encoding.UTF8) };
            using var resp = await _lab!.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!resp.IsSuccessStatusCode) throw new LabException((int)resp.StatusCode, (await resp.Content.ReadAsStringAsync(limit.Token)).Trim());
            // Disposing closes the connection, which stops the sandbox.
            await using var stream = await resp.Content.ReadAsStreamAsync(limit.Token);
            var typing = input is null ? Task.CompletedTask : TypeAsync(id, input, limit.Token);
            try { return await ReadAsync(stream, output, limit.Token); }
            finally
            {
                limit.Cancel();
                try { await typing; } catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException) { }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _log.LogInformation("Code Lab: stopped a program's sandbox ({Mode}) after its time limit", mode);
            return null;
        }
    }

    /// <summary>
    /// Up to <see cref="MaxShown"/> letters of each stream, then the exit code. A frame is an 8-byte header (kind: 1 output,
    /// 2 errors, 3 exit code; three zeros; the size big-endian), then the bytes. A letter split over two frames is joined.
    /// </summary>
    static async Task<int> ReadAsync(Stream stream, Func<string, bool, Task> output, CancellationToken ct)
    {
        var header = new byte[8];
        var buffer = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var decoders = new[] { Encoding.UTF8.GetDecoder(), Encoding.UTF8.GetDecoder() };
        var shown = new int[2];
        while (await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) == header.Length)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (header[0] == ExitFrame)
            {
                var code = new byte[Math.Min(size, 16)];
                await stream.ReadExactlyAsync(code, ct);
                return int.TryParse(Encoding.ASCII.GetString(code), out var exit) ? exit
                    : throw new LabException(500, "The program's sandbox ended without an exit code. The Code Lab server's log says why.");
            }
            int k = header[0] - 1;
            for (long left = size; left > 0;)
            {
                int n = (int)Math.Min(left, buffer.Length);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, n), ct);
                left -= n;
                if (k is not (0 or 1) || shown[k] > MaxShown) continue;
                var text = new string(chars, 0, decoders[k].GetChars(buffer, 0, n, chars, 0, flush: false));
                bool full = shown[k] + text.Length > MaxShown;
                if (full) text = text[..(MaxShown - shown[k])];
                shown[k] = full ? MaxShown + 1 : shown[k] + text.Length;
                if (text.Length > 0) await output(text, k == 1);
                if (full) await output("\n\x1eThe rest of the output was left out.\n", false);
            }
        }
        throw new IOException("The connection ended before the program did.");
    }

    /// <summary>Each line with its Enter, one request each.</summary>
    async Task TypeAsync(string id, ChannelReader<string> input, CancellationToken ct)
    {
        await foreach (var line in input.ReadAllAsync(ct))
            (await _lab!.PostAsync($"runs/{id}/input", new StringContent(line + "\n", Encoding.UTF8), ct)).Dispose();
    }

    /// <summary>503 means it already runs as many programs as it can.</summary>
    sealed class LabException(int status, string message) : Exception(message)
    {
        public int Status => status;
    }
}
