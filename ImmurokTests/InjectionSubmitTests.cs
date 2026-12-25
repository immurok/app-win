using System.Text.Json;
using ImmurokClient.Services;
using Xunit;

namespace ImmurokTests;

public class InjectionSubmitTests
{
    [Theory]
    [InlineData("next", "Next", true)]
    [InlineData("next", "Cancel", false)]
    [InlineData("other", "Next", false)]
    [InlineData("next", "", true)]
    [InlineData("", "Next", true)]
    [InlineData("", "", false)]
    public void RequiresAllCapturedAttributes(string id, string name, bool expected)
    {
        var target = new InjectionSubmit(InjectionSubmitMode.Button, id, name);
        var saved = JsonSerializer.Serialize(target);
        Assert.Equal(expected, JsonSerializer.Deserialize<InjectionSubmit>(saved)!.Matches("next", "Next"));
    }

    [Fact]
    public void NonButtonModesCannotMatchButtons()
    {
        Assert.Equal(InjectionSubmitMode.Automatic, new InjectionSubmit().Mode);
        Assert.False(new InjectionSubmit().Matches("next", "Next"));
        Assert.False(new InjectionSubmit(InjectionSubmitMode.Enter, "next", "Next").Matches("next", "Next"));
    }
}
