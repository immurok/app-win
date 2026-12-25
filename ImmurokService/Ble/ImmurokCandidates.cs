using System.Collections.Concurrent;

namespace ImmurokService.Ble;

// DeviceWatcher updates often contain only an ID and the connection state.
// Remember matching names from local enumeration without opening any BLE device.
internal sealed class ImmurokCandidates
{
    private readonly ConcurrentDictionary<string, byte> _named = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _byService = new(StringComparer.OrdinalIgnoreCase);

    // A paired endpoint and its installed GATT interface share a Windows container.
    // Never join on a missing or empty container ID.
    public void ObserveService(string id, Guid container, IReadOnlySet<Guid> serviceContainers)
    {
        if (container != Guid.Empty && serviceContainers.Contains(container))
            _byService.TryAdd(id, 0);
        else
            _byService.TryRemove(id, out _);
    }

    public bool HasService(string id) => _byService.ContainsKey(id);

    public void Observe(string id, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        if (name.Equals("immurok IK-1", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("immurok IK-1 (2)", StringComparison.OrdinalIgnoreCase))
            _named.TryAdd(id, 0);
        else
            _named.TryRemove(id, out _);
    }

    public void Remove(string id)
    {
        _named.TryRemove(id, out _);
        _byService.TryRemove(id, out _);
    }

    public bool Matches(string id, string? activeId, string? lastKnownId) =>
        id.Equals(activeId, StringComparison.OrdinalIgnoreCase) ||
        id.Equals(lastKnownId, StringComparison.OrdinalIgnoreCase) ||
        HasService(id) || _named.ContainsKey(id);
}
