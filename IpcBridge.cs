using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FastDesktop;

public static class IpcBridge
{
    // No environment-variable override to another user's / another session's pipe.
    public static string PipeName => $"fast_desktop_ipc_v2_{CurrentSid}_{SessionId}";
    public const int MaxPayloadBytes = 1024 * 1024; // includes all wire bytes (including CR and LF)
    public const int ConnectTimeoutMs = 1000;
    public const int PerConnectionTimeoutMs = 5000;
    public const int MaxConcurrentClients = 16;
    public const int MinRequestTimeoutMs = 50;
    public const int MaxRequestTimeoutMs = 60_000;
    private const int DefaultTimeoutMs = 8000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lazy<string> Sid = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new UnauthorizedAccessException("No current Windows user SID");
    });
    private static string CurrentSid => Sid.Value;
    private static readonly Lazy<uint> Session = new(() =>
    {
        using var process = Process.GetCurrentProcess();
        return (uint)process.SessionId;
    });
    private static uint SessionId => Session.Value;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", EntryPoint = "GetNamedPipeClientComputerNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientComputerName(SafePipeHandle pipe, StringBuilder name, uint capacity);

    // Win32 error 229 (ERROR_PIPE_LOCAL) explicitly identifies a local pipe.
    // A remote machine-name result or any other unverifiable failure is rejected,
    // even if its session number is numerically equal to ours.
    private static bool IsLocalPeer(SafePipeHandle pipe)
    {
        var buffer = new StringBuilder(256);
        bool remoteNameReturned = GetNamedPipeClientComputerName(pipe, buffer, (uint)buffer.Capacity);
        int error = Marshal.GetLastWin32Error();
        return !remoteNameReturned && error == 229;
    }

    private const int Pending = 0, Running = 1, Completed = 2, Expired = 3;

    // The state transition gives timeout and dispatch a single linearization point.
    // Cancelling a running item does NOT prove the underlying desktop action stopped.
    private sealed class QueuedRequest(long sequenceId, string jsonPayload, long deadlineTicks, CancellationToken token)
    {
        public long SequenceId { get; } = sequenceId;
        public string JsonPayload { get; } = jsonPayload;
        public long DeadlineTicks { get; } = deadlineTicks;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state = Pending;

        public double RemainingMs => (DeadlineTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;

        public bool TryStart()
        {
            if (Token.IsCancellationRequested || RemainingMs <= 0)
            {
                Expire();
                return false;
            }

            if (Interlocked.CompareExchange(ref _state, Running, Pending) != Pending)
                return false;

            // If expiry raced the CAS, never dispatch after an observed cancellation.
            if (Token.IsCancellationRequested || RemainingMs <= 0)
            {
                Expire();
                Drained.TrySetResult(true);
                return false;
            }
            return true;
        }

        public void Expire()
        {
            if (Interlocked.CompareExchange(ref _state, Expired, Pending) == Pending)
            {
                Completion.TrySetResult(Error("TIMEOUT_BEFORE_START", "The queued request expired before dispatch; no action was started."));
                Drained.TrySetResult(true);
            }
            else if (Volatile.Read(ref _state) == Running)
                Completion.TrySetResult(Error("UNKNOWN_OUTCOME", "The deadline elapsed after dispatch began; the action may have completed or may still be running. Observe the desktop before issuing any further action."));
        }

        public void Complete(string response)
        {
            Interlocked.CompareExchange(ref _state, Completed, Running);
            Completion.TrySetResult(response);
            Drained.TrySetResult(true);
        }
    }

    private static long _sequenceCounter;
    private static readonly Channel<QueuedRequest> Fifo = Channel.CreateBounded<QueuedRequest>(
        new BoundedChannelOptions(100)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    private static Task? _schedulerTask;
    private static readonly object InitLock = new();
    private static readonly SemaphoreSlim ClientSlots = new(MaxConcurrentClients, MaxConcurrentClients);

    private static string Error(string code, string message) =>
        JsonSerializer.Serialize(new { status = "FAILED", errorCode = code, error = code, message });

    private static long DeadlineAfter(int ms) =>
        Stopwatch.GetTimestamp() + (long)(ms * (double)Stopwatch.Frequency / 1000);

    public static void InitializeScheduler(DesktopController controller)
    {
        lock (InitLock)
        {
            if (_schedulerTask != null) return;
            _schedulerTask = Task.Run(async () =>
            {
                var reader = Fifo.Reader;
                while (await reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (reader.TryRead(out var item))
                    {
                        if (!item.TryStart()) continue;
                        try
                        {
                            // The scheduler must NOT attach a thread to another desktop.
                            item.Complete(ExecuteActionInternal(controller, item));
                        }
                        catch (DesktopActionTimeoutException ex)
                        {
                            item.Complete(Error(ex.ErrorCode, ex.Message));
                        }
                        catch (OperationCanceledException)
                        {
                            item.Complete(Error("UNKNOWN_OUTCOME", "Dispatch was interrupted; the action may already have taken effect."));
                        }
                        catch (Exception ex)
                        {
                            // After dispatch, never imply a native action definitely had no effect.
                            Console.Error.WriteLine($"[FastDesktop] Dispatch exception: {ex.GetType().Name}");
                            item.Complete(Error("UNKNOWN_OUTCOME", "An error occurred after dispatch began; verify the current state before continuing."));
                        }
                    }
                }
            });
        }
    }

    private static NamedPipeClientStream CreateClient() =>
        new(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    // Legacy callers can test presence, but use one request/connection for actual dispatch.
    public static bool IsDaemonRunning()
    {
        try
        {
            using var client = CreateClient();
            using var timer = new CancellationTokenSource(100);
            client.ConnectAsync(timer.Token).GetAwaiter().GetResult();
            return GetNamedPipeServerSessionId(client.SafePipeHandle, out uint s) && s == SessionId;
        }
        catch { return false; }
    }

    public static string SendToDaemon(string jsonRequest, int timeoutMs = DefaultTimeoutMs, CancellationToken cancellationToken = default) =>
        SendToDaemonAsync(jsonRequest, timeoutMs, cancellationToken).GetAwaiter().GetResult();

    private static async Task<string> SendToDaemonAsync(string jsonRequest, int timeoutMs, CancellationToken cancellationToken)
    {
        if (!ValidTimeout(timeoutMs))
            return Error("INVALID_ARGUMENT", $"Timeout must be {MinRequestTimeoutMs}–{MaxRequestTimeoutMs} ms.");

        JsonObject request;
        try
        {
            request = JsonNode.Parse(jsonRequest) as JsonObject ?? throw new JsonException();
            if (!TryValidateRequest(request, out int requestedTimeout, out string? invalid))
                return Error("INVALID_ARGUMENT", invalid!);
            if (request.ContainsKey("timeoutMs") || request.ContainsKey("deadlineMs"))
                timeoutMs = Math.Min(timeoutMs, requestedTimeout);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return Error("INVALID_ARGUMENT", "Request must be an unambiguous JSON object.");
        }
        bool dispatchMayHaveStarted = false;
        // Bound all IO phases including connect, and allow a short bounded response grace
        // to carry a definitive server-side timeout result rather than guessing.
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(timeoutMs + 2 * PerConnectionTimeoutMs);
        try
        {
            using var client = CreateClient();
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(overall.Token))
            {
                connect.CancelAfter(Math.Min(timeoutMs, ConnectTimeoutMs));
                await client.ConnectAsync(connect.Token).ConfigureAwait(false);
            }
            if (!GetNamedPipeServerSessionId(client.SafePipeHandle, out uint session) || session != SessionId)
                return Error("DAEMON_UNAVAILABLE", "Pipe server is not verifiably in the same local session.");

            // Do not let server execution outlive its configured request budget without
            // reporting uncertainty. Never send a second request automatically.
            request.Remove("deadlineMs");
            request["timeoutMs"] = timeoutMs;
            string payload = request.ToJsonString();
            if (Utf8.GetByteCount(payload) >= MaxPayloadBytes)
                return Error("PAYLOAD_TOO_LARGE", "Payload exceeds the 1 MiB wire limit.");
            byte[] bytes = Utf8.GetBytes(payload + "\n");

            dispatchMayHaveStarted = true; // even a failed WriteAsync can have sent some bytes
            using (var write = CancellationTokenSource.CreateLinkedTokenSource(overall.Token))
            {
                write.CancelAfter(PerConnectionTimeoutMs);
                await client.WriteAsync(bytes.AsMemory(), write.Token).ConfigureAwait(false);
                await client.FlushAsync(write.Token).ConfigureAwait(false);
            }
            string response = await ReadBoundedLineAsync(client, MaxPayloadBytes, overall.Token).ConfigureAwait(false);
            // Cannot treat malformed or partial replies as an action having succeeded.
            if (JsonNode.Parse(response) is not (JsonObject or JsonArray)) throw new JsonException();
            return response;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException
                                  or JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return dispatchMayHaveStarted
                ? Error("UNKNOWN_OUTCOME", "The pipe exchange ended before a complete response. The request may have executed; observe the desktop before continuing.")
                : Error("DAEMON_UNAVAILABLE", "No authorized daemon connection was established in the current Windows session.");
        }
    }

    public static void RunDaemon(DesktopController controller, CancellationToken ct = default)
    {
        if (!NativeMethods.IsAuthorizedInteractiveDesktop())
            throw new UnauthorizedAccessException("A daemon must be started from the authorized interactive WinSta0/Default desktop.");
        // Scope the singleton to the local session and user. A same-user process is still
        // inside this trust boundary; this is not authentication of a particular app.
        using var mutex = new Mutex(initiallyOwned: true, name: @"Local\" + PipeName + "_daemon", createdNew: out bool created);
        if (!created)
            throw new InvalidOperationException("A daemon already owns this user/session endpoint.");
        try
        {
            InitializeScheduler(controller);
            Console.Error.WriteLine($"[FastDesktop] Local same-user/elevation/session pipe: {PipeName}");
            ListenAsync(controller, ct).GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static async Task ListenAsync(DesktopController controller, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            bool slot = false;
            try
            {
                await ClientSlots.WaitAsync(ct).ConfigureAwait(false);
                slot = true;
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, MaxConcurrentClients,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (!IsLocalPeer(pipe.SafePipeHandle) || !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session) || session != SessionId)
                    continue; // no payload from another session or an unverifiable client
                var connected = pipe;
                pipe = null;
                slot = false; // handler owns slot and stream
                _ = HandleAndReleaseAsync(connected, controller, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No weak fallback pipe/ACL or desktop fallback on any failure.
                Console.Error.WriteLine($"[FastDesktop] Listener exception: {ex.GetType().Name}");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            finally
            {
                pipe?.Dispose();
                if (slot) ClientSlots.Release();
            }
        }
    }

    private static async Task HandleAndReleaseAsync(NamedPipeServerStream stream, DesktopController controller, CancellationToken daemonToken)
    {
        try
        {
            using (stream)
            {
                string line;
                try
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(daemonToken);
                    read.CancelAfter(PerConnectionTimeoutMs); // one total deadline, not a per-read timeout
                    line = await ReadBoundedLineAsync(stream, MaxPayloadBytes, read.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or DecoderFallbackException)
                {
                    // An incomplete, invalid, too-large or idle frame is closed without dispatch.
                    return;
                }

                string? validationResponse = null;
                int timeoutMs = DefaultTimeoutMs;
                try
                {
                    var request = JsonNode.Parse(line) as JsonObject;
                    if (request == null)
                        validationResponse = Error("INVALID_ARGUMENT", "Request must be a JSON object.");
                    else if (!TryValidateRequest(request, out timeoutMs, out string? invalid))
                        validationResponse = Error("INVALID_ARGUMENT", invalid!);
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
                {
                    validationResponse = Error("INVALID_ARGUMENT", "Malformed or ambiguous JSON request.");
                }

                // Validation failure is definitive only before dispatch. Never classify
                // a later exception as a harmless invalid argument.
                string response = validationResponse ??
                    await DispatchWithPeerMonitorAsync(stream, controller, line, timeoutMs, daemonToken).ConfigureAwait(false);

                using var write = CancellationTokenSource.CreateLinkedTokenSource(daemonToken);
                write.CancelAfter(PerConnectionTimeoutMs);
                if (Utf8.GetByteCount(response) >= MaxPayloadBytes)
                    response = Error("UNKNOWN_OUTCOME", "The action response exceeds the wire limit; verify current state.");
                byte[] output = Utf8.GetBytes(response + "\n");
                await stream.WriteAsync(output.AsMemory(), write.Token).ConfigureAwait(false);
                await stream.FlushAsync(write.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            // Connection lost. No retries or local execution.
        }
        finally { ClientSlots.Release(); }
    }

    // The pipe protocol accepts exactly one request; after it has been consumed
    // no other valid client bytes are expected. Monitor EOF/connection loss while
    // dispatch is queued or running. This cannot forcibly undo a native action.
    private static async Task<string> DispatchWithPeerMonitorAsync(NamedPipeServerStream stream,
        DesktopController controller, string line, int timeoutMs, CancellationToken daemonToken)
    {
        using var actionCancellation = CancellationTokenSource.CreateLinkedTokenSource(daemonToken);
        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(daemonToken);
        async Task ObservePeer()
        {
            try
            {
                byte[] one = new byte[1];
                _ = await stream.ReadAsync(one.AsMemory(), monitorCancellation.Token).ConfigureAwait(false);
                // Any data or EOF after the single complete request invalidates this connection.
                if (!monitorCancellation.IsCancellationRequested) actionCancellation.Cancel();
            }
            catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested) { }
            catch (IOException) { if (!monitorCancellation.IsCancellationRequested) actionCancellation.Cancel(); }
        }

        Task observer = ObservePeer();
        try
        {
            return await EnqueueRequest(controller, line, timeoutMs, actionCancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            monitorCancellation.Cancel();
            await observer.ConfigureAwait(false);
        }
    }

    private static bool ValidTimeout(int milliseconds) =>
        milliseconds >= MinRequestTimeoutMs && milliseconds <= MaxRequestTimeoutMs;

    private static void ValidateJsonTree(JsonNode? node)
    {
        // JsonNode lazily materializes object dictionaries. Enumerate every object
        // before accepting the operation, so duplicate keys at any depth fail
        // rather than allowing contradictory parameters to reach a native action.
        if (node is JsonObject obj)
        {
            foreach (var pair in obj) ValidateJsonTree(pair.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (var entry in array) ValidateJsonTree(entry);
        }
    }

    private static bool TryValidateRequest(JsonObject request, out int timeoutMs, out string? error)
    {
        timeoutMs = DefaultTimeoutMs;
        error = null;
        ValidateJsonTree(request);
        if (request["action"] is not JsonValue v || !v.TryGetValue<string>(out string? action) ||
            string.IsNullOrWhiteSpace(action))
        {
            error = "Request must include a non-empty action string.";
            return false;
        }
        if (request.ContainsKey("args") && request["args"] is not JsonObject)
        {
            error = "args must be a JSON object.";
            return false;
        }

        bool hasTimeout = request.ContainsKey("timeoutMs");
        bool hasDeadline = request.ContainsKey("deadlineMs");
        if (hasTimeout && hasDeadline)
        {
            error = "Supply only one request timeout.";
            return false;
        }
        if (hasTimeout || hasDeadline)
        {
            var node = request[hasTimeout ? "timeoutMs" : "deadlineMs"];
            if (node is not JsonValue jv || !jv.TryGetValue<int>(out timeoutMs) || !ValidTimeout(timeoutMs))
            {
                error = $"Request timeout must be a whole number in {MinRequestTimeoutMs}–{MaxRequestTimeoutMs} ms.";
                return false;
            }
        }
        return true;
    }

    // A single newline-terminated UTF-8 frame. EOF before LF, invalid UTF-8 and
    // overlength are errors, not partial requests; every byte counts, even CR.
    internal static async Task<string> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0 || maxBytes > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int wireBytes = 0;
        while (true)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("No complete newline-terminated IPC frame.");
            for (int i = 0; i < count; i++)
            {
                if (++wireBytes > maxBytes) throw new IOException("IPC frame exceeds the byte limit.");
                byte b = buffer[i];
                if (b != 10) { ms.WriteByte(b); continue; }
                if (i != count - 1) throw new IOException("Only one frame is accepted per connection.");
                byte[] frame = ms.ToArray();
                int length = frame.Length > 0 && frame[^1] == 13 ? frame.Length - 1 : frame.Length;
                if (length == 0) throw new IOException("Empty IPC frame.");
                return Utf8.GetString(frame, 0, length);
            }
        }
    }

    public static async Task<string> EnqueueRequest(DesktopController controller, string jsonRequest, int timeoutMs = DefaultTimeoutMs, CancellationToken ct = default)
    {
        if (!ValidTimeout(timeoutMs))
            return Error("INVALID_ARGUMENT", "Request timeout is outside the supported range.");

        InitializeScheduler(controller);
        long seq = Interlocked.Increment(ref _sequenceCounter);
        var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeoutMs);
        var token = timer.Token;
        var item = new QueuedRequest(seq, jsonRequest, DeadlineAfter(timeoutMs), token);
        var registration = token.Register(item.Expire);
        // A timeout response can return while native work is still running. Dispose
        // only after that work drains, never immediately upon the timeout response.
        _ = item.Drained.Task.ContinueWith(_ =>
        {
            registration.Dispose();
            timer.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        try
        {
            await Fifo.Writer.WriteAsync(item, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { item.Expire(); }
        return await item.Completion.Task.ConfigureAwait(false);
    }

    private static string ExecuteActionInternal(DesktopController controller, QueuedRequest item)
    {
        var node = JsonNode.Parse(item.JsonPayload)!.AsObject();
        string action = node["action"]!.GetValue<string>().ToLowerInvariant();
        var args = node["args"]?.AsObject() ?? new JsonObject();
        if (item.Token.IsCancellationRequested || item.RemainingMs <= 0)
            return Error("TIMEOUT_BEFORE_START", "Request expired before desktop dispatch.");
        // Re-check desktop authorization via the dispatcher/action context. A ping
        // only promises that this scheduler responded, not a successful GUI action.
        object result = action == "ping"
            ? new { pong = true, pid = Environment.ProcessId, sequenceId = item.SequenceId, timestamp = DateTime.UtcNow }
            : controller.ExecuteAction(action, args, item.Token, DateTime.UtcNow.AddMilliseconds(Math.Max(0, item.RemainingMs)));
        return JsonSerializer.Serialize(result);
    }

    // Pure in-process tests, no Windows desktop or production daemon is opened.
    internal static async Task<int> SelfTestAsync()
    {
        int passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("FAIL: " + name);
            Console.WriteLine("PASS " + name);
            passed++;
        }
        async Task<bool> Reject(byte[] input, int max)
        {
            using var s = new MemoryStream(input);
            try { _ = await ReadBoundedLineAsync(s, max, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException) { return true; }
            return false;
        }

        using (var s = new MemoryStream(Utf8.GetBytes("{\"a\":1}\r\n")))
            Check(await ReadBoundedLineAsync(s, 32, CancellationToken.None) == "{\"a\":1}", "CRLF UTF-8 frame");
        Check(await Reject(Utf8.GetBytes("{}"), 16), "EOF incomplete");
        Check(await Reject(Utf8.GetBytes(new string('\r', 16) + "\n"), 16), "CR byte flood");
        Check(await Reject(new byte[] { 0xc0, 0x80, 10 }, 16), "Invalid UTF-8");
        Check(await Reject(Utf8.GetBytes("{}\n{}\n"), 16), "Multiple frames rejected");
        Check(await Reject(Utf8.GetBytes("{}\n"), 2), "Wire limit includes terminator");

        var pending = new QueuedRequest(1, "{}", DeadlineAfter(1000), CancellationToken.None);
        pending.Expire();
        Check(!pending.TryStart() && (await pending.Completion.Task).Contains("TIMEOUT_BEFORE_START"), "Expired item cannot start");

        var running = new QueuedRequest(2, "{}", DeadlineAfter(1000), CancellationToken.None);
        Check(running.TryStart(), "Pending transitions to running");
        running.Expire();
        running.Complete("{}");
        Check((await running.Completion.Task).Contains("UNKNOWN_OUTCOME"), "Started timeout remains uncertain");

        var completed = new QueuedRequest(3, "{}", DeadlineAfter(1000), CancellationToken.None);
        Check(completed.TryStart(), "Normal dispatch starts");
        completed.Complete("{\"ok\":true}");
        completed.Expire();
        Check((await completed.Completion.Task).Contains("\"ok\":true"), "Completed result preserved");
        Check(!TryValidateRequest(new JsonObject { ["action"]="ping", ["timeoutMs"]=-1 }, out _, out _), "Negative timeout rejected");
        Check(!TryValidateRequest(new JsonObject { ["action"]="ping", ["timeoutMs"]=MaxRequestTimeoutMs+1 }, out _, out _), "Unbounded timeout rejected");
        Check(!TryValidateRequest(new JsonObject { ["action"]="ping", ["args"]=new JsonArray() }, out _, out _), "Invalid args rejected");
        bool RejectDuplicate(string payload)
        {
            try
            {
                return !TryValidateRequest(JsonNode.Parse(payload)!.AsObject(), out _, out _);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return true; }
        }
        Check(RejectDuplicate("{\"action\":\"ping\",\"action\":\"ping\"}"), "Duplicate action keys rejected");
        Check(RejectDuplicate("{\"action\":\"ping\",\"args\":{\"x\":1,\"x\":2}}"), "Nested duplicate keys rejected");
        // Real named-pipe transport test: random private test endpoint, never the
        // production pipe, no controller or desktop object, current-user/elevation ACL.
        string testPipe = "fast_desktop_ipc_selftest_" + Guid.NewGuid().ToString("N");
        using (var server = new NamedPipeServerStream(testPipe, PipeDirection.InOut, 1,
                   PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        using (var client = new NamedPipeClientStream(".", testPipe, PipeDirection.InOut,
                   PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        using (var deadline = new CancellationTokenSource(5000))
        {
            var accepting = server.WaitForConnectionAsync(deadline.Token);
            await client.ConnectAsync(deadline.Token);
            await accepting;
            Check(GetNamedPipeClientSessionId(server.SafePipeHandle, out uint clientSession) && clientSession == SessionId &&
                  GetNamedPipeServerSessionId(client.SafePipeHandle, out uint serverSession) && serverSession == SessionId,
                "Named-pipe peer sessions verified");
            Check(IsLocalPeer(server.SafePipeHandle), "Operating system identifies peer as local");
            Task<string> frameRead = ReadBoundedLineAsync(server, 64, deadline.Token);
            await client.WriteAsync(Utf8.GetBytes("{\"test\":true}\n").AsMemory(), deadline.Token);
            Check(await frameRead == "{\"test\":true}",
                "Isolated named-pipe complete frame");
            using var idle = new CancellationTokenSource(100);
            bool cancelled = false;
            try { _ = await ReadBoundedLineAsync(server, 64, idle.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "Idle pipe read cancelled by total deadline");
        }
        using (var absentClient = new NamedPipeClientStream(".", "fast_desktop_ipc_absent_" + Guid.NewGuid().ToString("N"),
                   PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        using (var connectDeadline = new CancellationTokenSource(100))
        {
            bool cancelled = false;
            try { await absentClient.ConnectAsync(connectDeadline.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "Absent isolated pipe connect deadline");
        }
        Console.WriteLine($"{passed}/{passed} IPC self-tests passed.");
        return 0;
    }
}
