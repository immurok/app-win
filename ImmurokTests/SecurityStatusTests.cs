using ImmurokClient.Services;
using ImmurokCommon.Protocol;
using ImmurokService.Ipc;
using Xunit;

namespace ImmurokTests;

public class SecurityStatusTests
{
    [Fact]
    public void FailedListenersAreReportedTogetherAndClearOnRecovery()
    {
        var status = new SecurityStatus();
        bool failed = true;
        status.RegisterPipe(PipeNames.SshAgent, () => failed);
        status.RegisterPipe(PipeNames.ClientService, () => false);
        status.RegisterPipe(PipeNames.Cli, () => failed);

        var names = status.GetFailedPipes();
        Assert.Equal(new[] { "immurok-cli", "openssh-ssh-agent" }, names);
        var info = SecurityStatusInfo.Parse("OK:service_pipe=contended;failed_pipes=" + string.Join(",", names))!;
        Assert.Equal(new[] { "security.status.pipe_cli", "security.status.pipe_ssh" }, info.PipeHintKeys);
        failed = false;
        Assert.Empty(status.GetFailedPipes());
    }

    [Theory]
    [InlineData("", "security.status.pipe_unknown")]
    [InlineData(";failed_pipes=future", "security.status.pipe_unknown")]
    [InlineData(";failed_pipes=immurok", "security.status.pipe_app")]
    public void ProvidesDetailsForNewAndLegacyServices(string suffix, string expected)
    {
        var info = SecurityStatusInfo.Parse("OK:service_pipe=contended" + suffix)!;
        Assert.Equal(expected, Assert.Single(info.PipeHintKeys));
        Assert.Equal("security.banner.pipe_contended", info.FirstProblem?.BannerKey);
    }

    [Fact]
    public void HealthyStatusShowsNoPipeWarning()
    {
        var info = SecurityStatusInfo.Parse("OK:service_pipe=ok;pairing_scope=user;owner=set")!;
        Assert.True(info.AllOk);
        Assert.Empty(info.PipeHintKeys);
    }
}
