namespace ImmurokCommon.Versioning;

/// <summary>
/// 应用版本号的比较："1.2.3" 或带预发布后缀的 "1.2.3-beta.1"（SemVer 写法，前面可带 v，后面可带 +构建信息）。
///
/// <para>发布约定：tag 带 <c>-</c> 的（v1.2.3-beta.1）在 GitHub 上是 pre-release，不会成为
/// <c>releases/latest</c>，所以正式版用户查不到它；装了 beta 的用户则要能被同号的正式版接走。</para>
/// </summary>
public readonly record struct ReleaseVersion(int Major, int Minor, int Patch, bool IsPrerelease)
{
    public static ReleaseVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text.Trim().TrimStart('v', 'V');
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        bool pre = false;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = true;
            if (dash == s.Length - 1) return null; // "1.2.3-"：后缀不能为空
            s = s[..dash];
        }

        string[] p = s.Split('.');
        // 三段；第四段（程序集版本的 build 号）有就忽略。
        if (p.Length is < 3 or > 4) return null;
        if (!TryPart(p[0], out int major) || !TryPart(p[1], out int minor) || !TryPart(p[2], out int patch)) return null;
        if (p.Length == 4 && !TryPart(p[3], out _)) return null;
        return new ReleaseVersion(major, minor, patch, pre);
    }

    private static bool TryPart(string s, out int value)
        => int.TryParse(s, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>
    /// 该不该把 <paramref name="offered"/> 当作 <paramref name="installed"/> 的升级提示出来。
    /// <list type="bullet">
    /// <item>预发布版从不提示——即使哪天它出现在「最新」里，也不把正式版用户带到 beta 上。</item>
    /// <item>数字更大的正式版：提示。</item>
    /// <item>数字相同、而装着的是预发布版（1.2.3-beta.1 → 1.2.3）：提示，beta 用户由正式版接走。</item>
    /// </list>
    /// </summary>
    public static bool IsUpgrade(ReleaseVersion offered, ReleaseVersion installed)
    {
        if (offered.IsPrerelease) return false;
        int c = offered.Major.CompareTo(installed.Major);
        if (c == 0) c = offered.Minor.CompareTo(installed.Minor);
        if (c == 0) c = offered.Patch.CompareTo(installed.Patch);
        return c > 0 || (c == 0 && installed.IsPrerelease);
    }
}
