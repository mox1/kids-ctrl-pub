using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using KidsCtrl.Shared;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Tray;

/// <summary>
/// The tray's end of the named pipe to the SYSTEM service. It connects, says hello, and reconnects when the service
/// restarts. Incoming messages are raised on the UI thread. Sending reports whether the message went out, so that callers
/// never wait for an answer to a dropped message. The downtime screen uses it too, with its own role.
/// </summary>
public sealed class TrayPipeClient : IDisposable
{
    readonly SynchronizationContext _ui;
    readonly string _role;
    long _disconnectedSince = Environment.TickCount64;
    readonly CancellationTokenSource _cts = new();
    NamedPipeClientStream? _pipe;
    volatile StreamWriter? _writer;
    readonly SemaphoreSlim _writeLock = new(1, 1);

    public event Action<TrayStatus>? StatusChanged;
    public event Action<BlockNotice>? Blocked;
    public event Action<RequestUpdate>? RequestUpdated;
    public event Action<bool, string?>? RegisterResult;
    /// <summary>The block ID says which card it is about, if any.</summary>
    public event Action<string?, string>? Error;
    public event Action<bool>? ConnectionChanged;
    public event Action<DowntimeNotice>? DowntimeChanged;
    public event Action<bool, string>? UnlockResult;
    public event Action? ExitRequested;
    /// <summary>The PC's accounts and whether Firefox is there.</summary>
    public event Action<SetupInfo>? SetupReceived;
    /// <summary>A plain answer: ok, and why not.</summary>
    public event Action<bool, string?>? Result;
    /// <summary>The block, ok, the message, and until when it is allowed.</summary>
    public event Action<string, bool, string, DateTimeOffset?>? AllowResult;
    /// <summary>For the warnings.</summary>
    public event Action<List<LimitState>>? LimitsChanged;
    /// <summary>Ask these processes to close, like their close button.</summary>
    public event Action<List<int>>? CloseWindowsRequested;

    public bool Connected => _writer != null;
    /// <summary>Zero while connected.</summary>
    public TimeSpan Disconnected => Connected ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _disconnectedSince));
    /// <summary>
    /// The other end runs in session 0, so it is the KidsCtrl service, not a program that took the pipe's name. Checked
    /// before a password is sent.
    /// </summary>
    public bool ServerIsService { get; private set; }

    public TrayPipeClient(SynchronizationContext ui, string role = TrayMessage.RoleTray)
    {
        _ui = ui;
        _role = role;
    }

    public void Start() => _ = Task.Run(RunLoop);

    async Task RunLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(3000, _cts.Token);
                _pipe = pipe;
                ServerIsService = GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var serverSession) && serverSession == 0;
                _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = false };
                Post(() => ConnectionChanged?.Invoke(true));
                await SendAsync(new TrayMessage { Type = TrayMessage.Hello, TrayVersion = ThisVersion, Role = _role });
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                while (pipe.IsConnected && !_cts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line is null) break;
                    if (TrayMessage.Parse(line) is { } msg) Dispatch(msg);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* service not up yet, or the pipe dropped */ }
            finally
            {
                var wasConnected = _writer != null;
                if (wasConnected) Interlocked.Exchange(ref _disconnectedSince, Environment.TickCount64);
                _writer = null;
                _pipe?.Dispose();
                _pipe = null;
                if (wasConnected) Post(() => ConnectionChanged?.Invoke(false));
            }
            try { await Task.Delay(2000, _cts.Token); } catch { break; }
        }
    }

    void Dispatch(TrayMessage msg) => Post(() =>
    {
        switch (msg.Type)
        {
            case TrayMessage.StatusType when msg.Status != null: StatusChanged?.Invoke(msg.Status); break;
            case TrayMessage.Blocked when msg.Block != null: Blocked?.Invoke(msg.Block); break;
            case TrayMessage.RequestUpdate when msg.Request != null: RequestUpdated?.Invoke(msg.Request); break;
            case TrayMessage.RegisterResult: RegisterResult?.Invoke(msg.Ok == true, msg.Message); break;
            case TrayMessage.Error: Error?.Invoke(msg.BlockId, msg.Message ?? "Error, try again."); break;
            case TrayMessage.DowntimeType when msg.Downtime != null: DowntimeChanged?.Invoke(msg.Downtime); break;
            case TrayMessage.UnlockResult: UnlockResult?.Invoke(msg.Ok == true, msg.Message ?? ""); break;
            case TrayMessage.Exit: ExitRequested?.Invoke(); break;
            case TrayMessage.SetupType when msg.Setup != null: SetupReceived?.Invoke(msg.Setup); break;
            case TrayMessage.Result: Result?.Invoke(msg.Ok == true, msg.Message); break;
            case TrayMessage.AllowResult when msg.BlockId != null: AllowResult?.Invoke(msg.BlockId, msg.Ok == true, msg.Message ?? "", msg.Until); break;
            case TrayMessage.LimitsType when msg.Limits != null: LimitsChanged?.Invoke(msg.Limits); break;
            case TrayMessage.CloseWindows when msg.Pids != null: CloseWindowsRequested?.Invoke(msg.Pids); break;
        }
    });

    void Post(Action a) => _ui.Post(_ => a(), null);

    /// <summary>False if it did not open within <paramref name="timeout"/>.</summary>
    public async Task<bool> WaitConnectedAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!Connected)
        {
            if (DateTime.UtcNow >= until || _cts.IsCancellationRequested) return false;
            try { await Task.Delay(100, _cts.Token); } catch { return false; }
        }
        return true;
    }

    public Task<bool> RequestStatus() => SendAsync(new TrayMessage { Type = TrayMessage.GetStatus });

    public Task<bool> AskParents(string blockId, string? note) =>
        SendAsync(new TrayMessage { Type = TrayMessage.AskParents, BlockId = blockId, Note = note });

    /// <summary>Refuses (false) unless the pipe's server is the service.</summary>
    public Task<bool> AllowWithPassword(string blockId, string password) =>
        ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.AllowWithPassword, BlockId = blockId, Password = password })
            : Task.FromResult(false);

    /// <summary>The service decides from the PC's log settings whether it is sent.</summary>
    public Task<bool> Log(string level, string message) =>
        SendAsync(new TrayMessage { Type = TrayMessage.Log, Level = level, Message = message });

    /// <summary>
    /// Without a running connection (the downtime screen failing, the tray crashing): connects, sends this line with
    /// <paramref name="role"/>, and waits until the service read it. No hello, because the service answers a hello and the
    /// pipe has no buffer. Only to a session 0 server. Best effort, a few seconds at most.
    /// </summary>
    public static void LogOnce(string role, string level, string message)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut);
            pipe.Connect(1500);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) || session != 0) return;
            var line = Encoding.UTF8.GetBytes(new TrayMessage { Type = TrayMessage.Log, Role = role, Level = level, Message = message }.ToJson() + "\n");
            var sent = Task.Run(() => { pipe.Write(line); pipe.WaitForPipeDrain(); });
            sent.Wait(3000);
        }
        catch { /* the service isn't there: nowhere to report it */ }
    }

    /// <summary>
    /// One question on its own connection, without hello (kidsctrl-tray --chat). Null when the service is not there or does
    /// not answer in time. Only a session 0 server is asked.
    /// </summary>
    public static TrayMessage? AskOnce(TrayMessage question, string answerType, TimeSpan timeout)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", TrayMessage.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(3000);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) || session != 0) return null;
            using var cts = new CancellationTokenSource(timeout);
            return Task.Run(async () =>
            {
                var line = Encoding.UTF8.GetBytes(question.ToJson() + "\n");
                await pipe.WriteAsync(line, cts.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                while (await TrayMessage.ReadLineAsync(reader, cts.Token) is { } text)
                    if (TrayMessage.Parse(text) is { } msg && msg.Type == answerType) return msg;
                return null;
            }).GetAwaiter().GetResult();
        }
        catch { return null; }
    }

    public Task<bool> SendUsage(UsageSample sample) =>
        SendAsync(new TrayMessage { Type = TrayMessage.Usage, UsageSample = sample });

    /// <summary>Refuses (false) unless the pipe's server is the service.</summary>
    public Task<bool> UnlockWithPassword(string password, int? minutes, DateTimeOffset? until) =>
        ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.UnlockWithPassword, Password = password, Minutes = minutes, Until = until })
            : Task.FromResult(false);

    /// <summary>Refuses (false) unless the pipe's server is the service.</summary>
    public Task<bool> CheckPassword(string password) =>
        ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.CheckPassword, Password = password }) : Task.FromResult(false);

    /// <summary><paramref name="minutes"/> null: until turned back on. The answer is an UnlockResult.</summary>
    public Task<bool> TurnOff(string password, int? minutes) =>
        ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.TurnOff, Password = password, Minutes = minutes }) : Task.FromResult(false);

    /// <summary>The answer is an UnlockResult. Refuses (false) unless the pipe's server is the service.</summary>
    public Task<bool> AddTime(string password, LimitAsk limit, int minutes, string? blockId) =>
        ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.AddTime, Password = password, Limit = limit, Minutes = minutes, BlockId = blockId })
            : Task.FromResult(false);

    public Task<bool> TurnOn() => ServerIsService ? SendAsync(new TrayMessage { Type = TrayMessage.TurnOn }) : Task.FromResult(false);

    /// <summary>Null when the service did not answer.</summary>
    public async Task<(bool Ok, string Message)?> PasswordAnswer(Func<Task<bool>> send)
    {
        var answer = new TaskCompletionSource<(bool, string)>();
        void OnResult(bool ok, string message) => answer.TrySetResult((ok, message));
        UnlockResult += OnResult;
        try { return await send() ? await answer.Task.WaitAsync(TimeSpan.FromSeconds(20)) : null; }
        catch (TimeoutException) { return null; }
        finally { UnlockResult -= OnResult; }
    }

    public Task<bool> AskUnlock(int? minutes, string? note) =>
        SendAsync(new TrayMessage { Type = TrayMessage.AskUnlock, Minutes = minutes, Note = note });

    public Task<bool> DowntimeShown(bool onTop) => SendAsync(new TrayMessage { Type = TrayMessage.DowntimeShown, OnTop = onTop });

    public Task<bool> AudioMuted(List<string> audioSessions) => SendAsync(new TrayMessage { Type = TrayMessage.AudioMuted, AudioSessions = audioSessions });

    /// <summary><paramref name="children"/>: the accounts ticked as children (null = the server decides).</summary>
    public Task<bool> Register(string serverUrl, string code, List<string>? children = null, bool? installExtension = null, bool? installFirefox = null) =>
        SendAsync(new TrayMessage { Type = TrayMessage.Register, ServerUrl = serverUrl, PairingCode = code, Children = children, InstallExtension = installExtension,
            InstallFirefox = installFirefox });

    public Task<bool> RequestSetup() => SendAsync(new TrayMessage { Type = TrayMessage.GetSetup });

    /// <summary>Elevated administrators only. See <see cref="Result"/>.</summary>
    public Task<bool> SetTimeZone() => SendAsync(new TrayMessage { Type = TrayMessage.SetTimeZone });

    /// <summary>False if the pipe is not connected or the write failed.</summary>
    async Task<bool> SendAsync(TrayMessage msg)
    {
        var writer = _writer;
        if (writer is null) return false;
        await _writeLock.WaitAsync();
        try
        {
            await writer.WriteLineAsync(msg.ToJson());
            await writer.FlushAsync();
            return true;
        }
        catch { return false; /* the read loop reconnects */ }
        finally { _writeLock.Release(); }
    }

    public static string ThisVersion => typeof(TrayPipeClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    public void Dispose()
    {
        _cts.Cancel();
        _pipe?.Dispose();
    }
}
