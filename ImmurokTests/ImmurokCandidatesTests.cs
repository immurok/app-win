using ImmurokService.Ble;
using Xunit;

namespace ImmurokTests;

public class ImmurokCandidatesTests
{
    [Fact]
    public void MatchesRenamedDeviceOnlyThroughItsOwnServiceContainer()
    {
        var candidates = new ImmurokCandidates();
        var container = Guid.NewGuid();
        var services = new HashSet<Guid> { container, Guid.Empty };
        candidates.ObserveService("key", container, services);
        candidates.Observe("key", "Custom name");
        candidates.ObserveService("mouse", Guid.NewGuid(), services);
        candidates.ObserveService("unknown", Guid.Empty, services);
        Assert.True(candidates.Matches("key", null, null));
        Assert.False(candidates.Matches("mouse", null, null));
        Assert.False(candidates.Matches("unknown", null, null));
        candidates.Remove("key");
        Assert.False(candidates.Matches("key", null, null));
    }

    [Fact]
    public void MissingServiceClearsOldMatchAndPreservesNameAndIdFallbacks()
    {
        var candidates = new ImmurokCandidates();
        var container = Guid.NewGuid();
        var services = new HashSet<Guid> { container };
        candidates.ObserveService("key", container, services);
        services.Clear();
        candidates.ObserveService("key", container, services);
        Assert.False(candidates.Matches("key", null, null));
        Assert.True(candidates.Matches("key", "key", null));
        candidates.Observe("key", "immurok IK-1");
        Assert.True(candidates.Matches("key", null, null));
    }

    [Theory]
    [InlineData("Keyboard")]
    [InlineData("Mouse")]
    [InlineData("immurok IK-10")]
    [InlineData("immurok IK-1 Keyboard")]
    [InlineData(null)]
    public void ExcludesUnrelatedDevices(string? name)
    {
        var candidates = new ImmurokCandidates();
        candidates.Observe("other", name);
        Assert.False(candidates.Matches("other", "active", "last"));
    }

    [Theory]
    [InlineData("immurok IK-1")]
    [InlineData("immurok IK-1 (2)")]
    public void RemembersBothHostNamesUntilRemovalOrRename(string name)
    {
        var candidates = new ImmurokCandidates();
        candidates.Observe("new", name);
        candidates.Observe("new", null);
        Assert.True(candidates.Matches("new", null, null));
        candidates.Remove("new");
        Assert.False(candidates.Matches("new", null, null));
        candidates.Observe("new", name);
        candidates.Observe("new", "Mouse");
        Assert.False(candidates.Matches("new", null, null));
    }

    [Fact]
    public void RecognizesKnownIdsWithoutFirmwareNames()
    {
        var candidates = new ImmurokCandidates();
        candidates.Observe("active", "Custom name");
        Assert.True(candidates.Matches("active", "active", null));
        Assert.True(candidates.Matches("last", null, "last"));
    }
}
