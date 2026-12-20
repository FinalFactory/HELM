using System.Net;
using System.Net.Sockets;

namespace Helm.App.ViewModels.Network;

/// <summary>Reverse DNS: the host name of an address.</summary>
public interface IHostNameResolver
{
    /// <summary>The name, or null when the address has none (no PTR record) or the lookup failed.</summary>
    Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellation);
}

/// <summary>
/// A session that knows the names of its own addresses (the demo), so the page does not ask the real DNS about
/// synthetic ones.
/// </summary>
public interface IHostNameSource
{
    IHostNameResolver HostNameResolver { get; }
}

/// <summary>The system resolver (<see cref="Dns.GetHostEntryAsync(IPAddress)"/>).</summary>
public sealed class DnsHostNameResolver : IHostNameResolver
{
    public static DnsHostNameResolver Instance { get; } = new();

    public async Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            var entry = await Dns.GetHostEntryAsync(address).WaitAsync(cancellation).ConfigureAwait(false);
            var name = entry.HostName;
            // Some resolvers answer with the address itself when there is no PTR record: that is not a name.
            return string.IsNullOrWhiteSpace(name) || IPAddress.TryParse(name, out _) ? null : name;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

public enum HostNameState : byte
{
    /// <summary>The lookup is under way.</summary>
    Resolving,

    Resolved,

    /// <summary>No name: no PTR record, the lookup failed or timed out.</summary>
    Unresolved,

    /// <summary>Not looked up: loopback, unspecified or multicast addresses have no meaningful name.</summary>
    Local,
}

/// <param name="State">Where the lookup stands.</param>
/// <param name="Name">The name when resolved; the fixed text of a local address.</param>
public readonly record struct HostName(HostNameState State, string? Name)
{
    public const string ResolvingText = "resolving …";
    public const string UnresolvedText = "unresolved";

    /// <summary>What a table shows: the name, "resolving …", "unresolved" or "localhost".</summary>
    public string Text => State switch
    {
        HostNameState.Resolved or HostNameState.Local => Name ?? UnresolvedText,
        HostNameState.Resolving => ResolvingText,
        _ => UnresolvedText,
    };

    public bool IsResolved => State == HostNameState.Resolved;
}

/// <summary>
/// Reverse-DNS names of remote addresses, resolved in the background and cached for the life of the page: each
/// address is looked up once, at most <see cref="MaxConcurrent"/> at a time, each lookup bounded by a timeout.
/// Lookups never run on the calling (UI) thread: they start on the background scheduler. Results (also failures, as
/// "unresolved") are cached; <see cref="Resolved"/> is raised on a background thread after each one. Thread-safe.
/// </summary>
public sealed class HostNameCache
{
    /// <summary>Lookups in flight at once; the rest wait in a queue.</summary>
    public const int MaxConcurrent = 4;

    /// <summary>Cached addresses before the cache starts over (a long-running page on a busy machine).</summary>
    public const int Capacity = 4096;

    private readonly Lock _lock = new();
    private readonly IHostNameResolver _resolver;
    private readonly Action<Action> _background;
    private readonly TimeSpan _timeout;
    private readonly Dictionary<IPAddress, HostName> _names = [];
    private readonly Queue<IPAddress> _queue = new();
    private int _running;

    /// <param name="resolver">The resolver (the system's, the demo's, a test's).</param>
    /// <param name="background">Starts work off the UI thread; null uses the thread pool.</param>
    /// <param name="timeout">How long one lookup may take before it counts as unresolved; null is 3 s.</param>
    public HostNameCache(IHostNameResolver resolver, Action<Action>? background = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;
        _background = background ?? (static work => ThreadPool.QueueUserWorkItem(static w => w(), work, false));
        _timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    /// <summary>Raised (on a background thread) when a lookup finished.</summary>
    public event Action? Resolved;

    /// <summary>The name of an address as far as known; starts its lookup when it was never asked for.</summary>
    public HostName Lookup(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (LocalName(address) is { } local)
        {
            return local;
        }

        var start = false;
        lock (_lock)
        {
            if (_names.TryGetValue(address, out var known))
            {
                return known;
            }

            if (_names.Count >= Capacity)
            {
                _names.Clear();
            }

            _names[address] = new HostName(HostNameState.Resolving, null);
            _queue.Enqueue(address);
            if (_running < MaxConcurrent)
            {
                _running++;
                start = true;
            }
        }

        if (start)
        {
            _background(Next);
        }

        return new HostName(HostNameState.Resolving, null);
    }

    /// <summary>The fixed name of an address that is not looked up, or null for one that is.</summary>
    public static HostName? LocalName(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (IPAddress.IsLoopback(address))
        {
            return new HostName(HostNameState.Local, "localhost");
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return new HostName(HostNameState.Local, "any");
        }

        var multicast = address.AddressFamily == AddressFamily.InterNetworkV6
            ? address.IsIPv6Multicast
            : (address.GetAddressBytes()[0] & 0xF0) == 0xE0;
        return multicast || address.Equals(IPAddress.Broadcast)
            ? new HostName(HostNameState.Local, "multicast")
            : null;
    }

    /// <summary>Takes the next queued address and looks it up; chains to the next when done.</summary>
    private void Next()
    {
        IPAddress address;
        lock (_lock)
        {
            if (!_queue.TryDequeue(out address!))
            {
                _running--;
                return;
            }
        }

        Task<string?> lookup;
        try
        {
            lookup = _resolver.ResolveAsync(address, CancellationToken.None).WaitAsync(_timeout);
        }
        catch (ArgumentException)
        {
            lookup = Task.FromResult<string?>(null);
        }

        lookup.ContinueWith(static (task, state) =>
        {
            var (cache, address) = ((HostNameCache, IPAddress))state!;
            // A timeout or a failed lookup is an honest "unresolved", cached like a missing PTR record.
            var name = task.IsCompletedSuccessfully ? task.Result : null;
            cache.Done(address, name);
        }, (this, address), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Done(IPAddress address, string? name)
    {
        lock (_lock)
        {
            _names[address] = name is { Length: > 0 }
                ? new HostName(HostNameState.Resolved, name)
                : new HostName(HostNameState.Unresolved, null);
        }

        Resolved?.Invoke();
        Next();
    }
}
