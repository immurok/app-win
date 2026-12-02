using ImmurokCommon.Versioning;
using Xunit;

namespace ImmurokTests;

/// <summary>应用升级提示的版本比较：正式版用户不被带到 beta，beta 用户由正式版接走。</summary>
public class ReleaseVersionTests
{
    private static bool Offer(string offered, string installed)
        => ReleaseVersion.IsUpgrade(ReleaseVersion.Parse(offered)!.Value, ReleaseVersion.Parse(installed)!.Value);

    [Theory]
    [InlineData("0.7.7", "0.7.6")]              // 普通升级
    [InlineData("v0.8.0", "0.7.9")]             // tag 带 v
    [InlineData("0.7.7", "0.7.7-beta.1")]       // beta 用户由同号正式版接走
    [InlineData("0.7.8", "0.7.7-beta.2")]
    [InlineData("0.7.7", "0.7.6.0")]            // 程序集版本的四段写法
    public void Stable_release_is_offered(string offered, string installed)
        => Assert.True(Offer(offered, installed));

    [Theory]
    [InlineData("0.7.7", "0.7.7")]              // 已是最新
    [InlineData("0.7.6", "0.7.7")]              // 本机更新
    [InlineData("0.7.6", "0.7.7-beta.1")]       // beta 比线上正式版新
    [InlineData("0.7.7-beta.1", "0.7.6")]       // 预发布版从不提示给正式版用户
    [InlineData("0.7.7-beta.2", "0.7.7-beta.1")]
    [InlineData("0.8.0-rc.1", "0.7.7")]
    public void Nothing_is_offered(string offered, string installed)
        => Assert.False(Offer(offered, installed));

    [Theory]
    [InlineData("0.7.7-beta.1+abc123", 0, 7, 7, true)]   // SourceLink 追加的 +commit
    [InlineData("1.2.3", 1, 2, 3, false)]
    public void Parses(string text, int major, int minor, int patch, bool pre)
        => Assert.Equal(new ReleaseVersion(major, minor, patch, pre), ReleaseVersion.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("0.7")]
    [InlineData("0.7.x")]
    [InlineData("0.7.7-")]
    [InlineData("latest")]
    public void Rejects_garbage(string text) => Assert.Null(ReleaseVersion.Parse(text));
}
