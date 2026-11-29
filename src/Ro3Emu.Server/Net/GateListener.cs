using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Ro3Emu.Server.Net;

/// <summary>Accepts TCP connections on one port and runs a <see cref="PhonestChannel"/> per client.</summary>
public abstract partial class GateListener(IPAddress address, int port, ILogger log, Diagnostics.ServerMetrics? metrics = null) : BackgroundService
{
    private const int MaxServeTasks = 4096;
    private readonly object _servesGate = new();
    private readonly Dictionary<long, (Socket Socket, Task Task)> _serves = [];
    private readonly Dictionary<IPAddress, int> _perAddress = [];

    /// <summary>
    /// Open connections one remote address may hold on this gate. A player needs one per gate (two for a moment while
    /// reconnecting), so this leaves room for a household or a LAN party behind one NAT while a single host can no
    /// longer take every slot. Loopback is exempt: local play and the load tests run hundreds of bots from it.
    /// </summary>
    internal int MaxPerAddress { get; init; } = 64;
    internal bool ExemptLoopback { get; init; } = true;
    /// <summary>The client opens its encrypted session right after connecting.</summary>
    internal TimeSpan EncryptDeadline { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>...and signs in right after that; a connection that has done neither by then is dropped.</summary>
    internal TimeSpan SignInDeadline { get; init; } = TimeSpan.FromMinutes(2);
    private readonly AsyncLocal<IDisposable?> _serveCompletion = new();
    private long _nextServeId;
    private bool _stopping;
    public bool DrainSucceeded { get; private set; } = true;
    public int OutstandingServeTasks { get { lock (_servesGate) return _serves.Count; } }
    protected ILogger Log { get; } = log;
    protected Diagnostics.ServerMetrics? Metrics { get; } = metrics;

    protected abstract string Name { get; }

    protected abstract ValueTask OnFrameAsync(PhonestChannel channel, ushort index, ReadOnlyMemory<byte> body);

    protected virtual ValueTask OnDisconnectedAsync(PhonestChannel channel) => ValueTask.CompletedTask;
    /// <summary>True once the connection belongs to an account (see <see cref="SignInDeadline"/>).</summary>
    protected virtual bool IsSignedIn(PhonestChannel channel) => true;
    protected virtual IDisposable? ReserveServeCompletion() => null;
    protected virtual void OnCleanupFailed(PhonestChannel channel, Exception error) { }
    protected IDisposable? CurrentServeCompletion => _serveCompletion.Value;

    private Socket? _listener;

    /// <summary>
    /// Binds before the host reports started. ExecuteAsync runs in the background, so listening there would leave a
    /// moment after startup where connections are refused.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(address, port));
            listener.Listen(512); // a realm start is a burst of connects (Kestrel's default backlog too)
        }
        catch
        {
            listener.Dispose();
            throw;
        }
        _listener = listener;
        Log.LogInformation("{Name} listening on {Address}:{Port}", Name, address, port);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = _listener!;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var socket = await listener.AcceptAsync(stoppingToken);
                socket.NoDelay = true;
                var remote = (socket.RemoteEndPoint as IPEndPoint)?.Address is { } ip && !(ExemptLoopback && IPAddress.IsLoopback(ip))
                    ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip) : null;
                lock (_servesGate)
                {
                    if (_stopping || _serves.Count >= MaxServeTasks)
                    {
                        socket.Dispose();
                        continue;
                    }
                    if (remote != null && _perAddress.GetValueOrDefault(remote) >= MaxPerAddress)
                    {
                        if (_crowdedLog.Allow(out _)) Log.LogWarning("{Name}: {Remote} refused, it already holds {Count} connections", Name, remote, MaxPerAddress);
                        socket.Dispose();
                        continue;
                    }
                    long id = ++_nextServeId;
                    IDisposable? completion;
                    try { completion = ReserveServeCompletion(); }
                    catch (InvalidOperationException)
                    {
                        socket.Dispose();
                        continue;
                    }
                    // No cancellation token on Task.Run: a canceled dispatch must still dispose its socket.
                    var task = Task.Run(() => ServeAsync(socket, completion, stoppingToken), CancellationToken.None);
                    _serves.Add(id, (socket, task));
                    if (remote != null) _perAddress[remote] = _perAddress.GetValueOrDefault(remote) + 1;
                    var removed = task.ContinueWith(_ =>
                        {
                            lock (_servesGate)
                            {
                                _serves.Remove(id);
                                if (remote != null && --_perAddress[remote] == 0) _perAddress.Remove(remote);
                            }
                        },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    // Stop drains the removal, not just the serve: the count it reports is then already down.
                    if (_serves.ContainsKey(id)) _serves[id] = (socket, removed);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_servesGate) _stopping = true;
        await base.StopAsync(cancellationToken);
        Task[] outstanding;
        lock (_servesGate)
        {
            // RunAsync observes the canceled receive token; each channel's existing DisposeAsync policy
            // must retain its chance to flush queued output before the socket closes.
            outstanding = [.. _serves.Values.Select(s => s.Task)];
        }
        try { await WaitForServesAsync(Task.WhenAll(outstanding), cancellationToken); }
        catch (Exception e) when (e is TimeoutException || (e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            DrainSucceeded = false;
            Log.LogError("{Name} serve drain incomplete: {Count} connection tasks remain", Name, OutstandingServeTasks);
        }
        catch (Exception e)
        {
            DrainSucceeded = false;
            Log.LogError(e, "{Name} serve drain failed", Name);
        }
    }

    /// <summary>
    /// How long a stop may still wait for the open connections to finish closing (each runs its player's logout). The
    /// game gate shares the realm's whole stop budget with the game loop (Ro3Emu:ShutdownDrainSeconds).
    /// </summary>
    /// <remarks>Null: this gate's own <see cref="DefaultDrain"/> from the start of its stop.</remarks>
    protected virtual TimeSpan? SharedDrainRemaining() => null;

    internal static readonly TimeSpan DefaultDrain = TimeSpan.FromSeconds(5);

    /// <summary>Waits for the connections in slices, reporting how many are left, until they finish or the budget is spent.</summary>
    private async Task WaitForServesAsync(Task all, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        TimeSpan Left()
        {
            var left = SharedDrainRemaining() ?? DefaultDrain - Stopwatch.GetElapsedTime(started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
        var slice = TimeSpan.FromSeconds(5);
        while (true)
        {
            if (all.IsCompleted) { await all; return; }
            var left = Left();
            // A budget spent by an earlier stage fails only a gate that still has connections open.
            if (left == TimeSpan.Zero) throw new TimeoutException();
            try
            {
                await all.WaitAsync(left < slice ? left : slice, cancellationToken);
                return;
            }
            catch (TimeoutException) when (Left() > TimeSpan.Zero)
            {
                double seconds = Left().TotalSeconds;
                if (Log.IsEnabled(LogLevel.Information)) LogDrainProgress(Log, Name, OutstandingServeTasks, seconds);
            }
        }
    }

    private async Task ServeAsync(Socket socket, IDisposable? completion, CancellationToken ct)
    {
        _serveCompletion.Value = completion;
        try
        {
            await using var channel = new PhonestChannel(socket, Log) { Metrics = Metrics?.Connect() };
            Log.LogDebug("{Name}: {Remote} connected", Name, channel.Remote);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watch = WatchHandshakeAsync(channel, deadline);
            try
            {
                await channel.RunAsync(OnFrameAsync, deadline.Token);
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException)
            {
            }
            catch (Exception e) when (e is InvalidDataException or Google.Protobuf.InvalidProtocolBufferException)
            {
                // Bytes that are not the client's framing (port scanners, a wrong key): one line without a stack.
                if (_notAFrameLog.Allow(out long suppressed)) LogNotAFrame(Log, Name, channel.Remote, e.Message, suppressed);
            }
            catch (Exception e)
            {
                Log.LogError(e, "{Name}: {Remote} failed", Name, channel.Remote);
            }
            finally
            {
                try { await OnDisconnectedAsync(channel); }
                catch (Exception e)
                {
                    DrainSucceeded = false;
                    OnCleanupFailed(channel, e);
                    Log.LogError(e, "{Name}: {Remote} disconnect cleanup failed", Name, channel.Remote);
                }
                Log.LogDebug("{Name}: {Remote} disconnected", Name, channel.Remote);
                deadline.Cancel();
                await watch;
            }
        }
        finally { _serveCompletion.Value = null; completion?.Dispose(); }
    }

    // The reasons are the framing's and protobuf's own short messages, not client text.
    [LoggerMessage(Level = LogLevel.Warning, Message = "{Name}: {Remote} sent data that is not a client frame ({Reason}); closing ({Suppressed} more since the last such line)")]
    private static partial void LogNotAFrame(ILogger logger, string name, string remote, string reason, long suppressed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shutdown: {Name} waits for {Count} connections to log out, {Seconds:F0} s left")]
    private static partial void LogDrainProgress(ILogger logger, string name, int count, double seconds);

    // Anyone on the internet can trigger these once per connection: at most one line each per 10 s for this gate.
    private readonly Micro.LogThrottle _notAFrameLog = new(), _handshakeLog = new(), _crowdedLog = new();

    /// <summary>Ends a connection that has not encrypted, or not signed in, in time (it would hold a slot forever).</summary>
    private async Task WatchHandshakeAsync(PhonestChannel channel, CancellationTokenSource deadline)
    {
        try
        {
            await Task.Delay(EncryptDeadline, deadline.Token);
            if (!channel.Encrypted)
            {
                if (_handshakeLog.Allow(out _)) Log.LogWarning("{Name}: {Remote} did not open an encrypted session in time; closing", Name, channel.Remote);
                deadline.Cancel();
                return;
            }
            if (SignInDeadline > EncryptDeadline) await Task.Delay(SignInDeadline - EncryptDeadline, deadline.Token);
            if (!IsSignedIn(channel))
            {
                if (_handshakeLog.Allow(out _)) Log.LogWarning("{Name}: {Remote} did not sign in in time; closing", Name, channel.Remote);
                deadline.Cancel();
            }
        }
        catch (OperationCanceledException) { }
    }
}
