namespace DotHarness.Acp.Rpc;

public sealed class AcpRequestContext
{
    private static readonly AsyncLocal<AcpRequestContext?> Active = new();
    private readonly object _gate = new();
    private List<Func<CancellationToken, Task>>? _afterReply;
    private bool _completed;

    internal AcpRequestContext(string method) => Method = method;

    public static AcpRequestContext? Current => Active.Value;

    public string Method { get; }

    public void OnReplySent(Func<CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            if (_completed)
                throw new InvalidOperationException("Cannot register a post-reply callback after the request has completed.");
            (_afterReply ??= []).Add(callback);
        }
    }

    public void OnReplySent(Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        OnReplySent(_ => callback());
    }

    public static void ScheduleAfterReply(Func<CancellationToken, Task> callback)
    {
        var current = Current
            ?? throw new InvalidOperationException("No active ACP request context is available.");
        current.OnReplySent(callback);
    }

    public static void ScheduleAfterReply(Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ScheduleAfterReply(_ => callback());
    }

    internal Scope Enter() => new(this);

    internal IReadOnlyList<Func<CancellationToken, Task>>? TakeCallbacks()
    {
        lock (_gate)
        {
            _completed = true;
            var callbacks = _afterReply;
            _afterReply = null;
            return callbacks;
        }
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly AcpRequestContext? _previous;

        internal Scope(AcpRequestContext current)
        {
            _previous = Active.Value;
            Active.Value = current;
        }

        public void Dispose() => Active.Value = _previous;
    }
}
