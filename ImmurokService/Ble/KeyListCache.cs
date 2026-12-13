using System.Text.Json;
using ImmurokCommon.Ble;
using ImmurokService.Security;
using Microsoft.Extensions.Logging;

namespace ImmurokService.Ble;

/// <summary>列表里的一条：槽位、名字、附加信息（OTP = 服务名，SSH = SHA256 指纹，API = 空）。</summary>
public sealed record KeyListEntry(byte Index, string Name, string Extra);

/// <summary>本机发起的一次写入，写成功后用来就地补丁缓存（见 <see cref="KeyListCache.ApplyAsync"/>）。</summary>
public abstract record KeyListChange
{
    /// <summary>新增一条（固件追加在末尾）。ExpectedIndex：设备报告的新槽位（SSH 生成会回），不知道就 null。</summary>
    public sealed record Added(string Name, string Extra, byte? ExpectedIndex = null) : KeyListChange;
    /// <summary>删除一条。固件是 swap-delete：最后一条搬进被删的槽位。</summary>
    public sealed record Deleted(byte Index) : KeyListChange;
    /// <summary>改名（OTP 连服务名）。Extra 为 null 表示附加信息不变（SSH 指纹 / API）。</summary>
    public sealed record Renamed(byte Index, string Name, string? Extra) : KeyListChange;
}

/// <summary>
/// 密钥库列表缓存（对齐 Linux daemon 的 keystore 摘要缓存）。
///
/// 列表要逐条 KEY_READ 读名字，满的 TOTP 有 128 条，一条一个来回，几十秒。固件的 KEY_COUNT 同时回
/// 该类所有条目字节的校验和（任何增删改名都会变），所以先发这一条：数量 + 校验和与缓存记的一致就直接
/// 用缓存，不一致才整批重读。校验和为 0（老固件）永远不算命中。
///
/// 缓存按 Windows 用户分档，落在 <c>%ProgramData%\immurok\users\&lt;SID&gt;\keylist-cache-v2.json</c>
/// （目录只有 SYSTEM / Administrators 能进），服务重启后第一次打开也不用重读。存的只有名字、
/// OTP 服务名和 SSH 指纹，不含任何秘密。
///
/// 本机发起的增 / 删 / 改名不必重读：校验和覆盖条目的秘密区（SSH 私钥、OTP 种子、API 值，改名时
/// 固件保留的密文），主机算不出来，所以不能「本地算一遍再比」；改为写入前先确认缓存与设备一致
/// （<see cref="IsFreshAsync"/>），写成功后把这一处变化套到缓存上，并记下设备报的新摘要
/// （<see cref="ApplyAsync"/>）——对齐 Linux daemon 的 cache patched。任何一步对不上就作废缓存，
/// 下次列表整批重读，不会留下错的缓存。
/// </summary>
public sealed class KeyListCache
{
    // v2：v1 可能存着并发读公钥时拼错的 SSH 指纹（BleManager._resultGate 修复前），而设备摘要没变就会
    // 一直命中，所以换文件名整体作废；旧文件见到就删。
    private const string FileName = "keylist-cache-v2.json";
    private static readonly string[] LegacyFileNames = { "keylist-cache.json" };

    private readonly BleManager _ble;
    private readonly UserProfiles _profiles;
    private readonly ILogger<KeyListCache> _log;

    // 同一时刻只让一个列表读设备：两个页面 / imk 同时刷新时，后到的等前一个读完，多半就能命中缓存。
    private readonly SemaphoreSlim _gate = new(1, 1);

    // 内存里的那份，对应 _loadedDir 这个用户目录；换了用户就从对方目录重新加载。
    private string? _loadedDir;
    private Dictionary<byte, CachedList> _lists = new();

    private sealed record CachedList(int Count, uint Checksum, List<KeyListEntry> Entries);

    public KeyListCache(BleManager ble, UserProfiles profiles, ILogger<KeyListCache> log)
    {
        _ble = ble;
        _profiles = profiles;
        _log = log;
    }

    /// <summary>
    /// 某类的完整列表。读不到（断开 / 超时 / 应答错位）返回 null——调用方别当成「没有条目」。
    /// <paramref name="progress"/>(已读, 总数) 只在真去设备读时回调；命中缓存一次都不调。
    /// </summary>
    public async Task<IReadOnlyList<KeyListEntry>?> GetAsync(byte cat, Action<int, int>? progress = null,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            KeyDigest? before = await _ble.GetKeyDigestAsync(cat).ConfigureAwait(false);
            if (before is not { } digest) return null;

            EnsureLoaded();
            if (_lists.TryGetValue(cat, out var cached) && digest.Matches(new KeyDigest(cached.Count, cached.Checksum)))
            {
                _log.LogDebug("密钥列表缓存命中：类别 {Cat}，{Count} 条", cat, cached.Count);
                return cached.Entries;
            }

            var entries = new List<KeyListEntry>(digest.Count);
            bool complete = true;
            for (byte i = 0; i < digest.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(i, digest.Count);
                KeyListEntry? e = await ReadEntryAsync(cat, i).ConfigureAwait(false);
                if (e is null) { complete = false; continue; }
                entries.Add(e);
            }
            progress?.Invoke(digest.Count, digest.Count);

            // 读的过程中设备内容变了（别处同时在增删）：这批结果对不上开头那个摘要，不落缓存。
            KeyDigest? after = await _ble.GetKeyDigestAsync(cat).ConfigureAwait(false);
            if (complete && after == digest && (digest.Checksum != 0 || digest.Count == 0))
            {
                _lists[cat] = new CachedList(digest.Count, digest.Checksum, entries);
                Save();
                _log.LogInformation("密钥列表已重读并缓存：类别 {Cat}，{Count} 条", cat, entries.Count);
            }
            else
            {
                _lists.Remove(cat);
                _log.LogInformation("密钥列表已重读（未缓存：完整={Complete}，校验和 0x{Checksum:x8}）",
                    complete, digest.Checksum);
            }
            return entries;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 写入前调用：缓存此刻是否与设备一致（多一条 KEY_COUNT）。不一致（另一台主机改过、从没读过）
    /// 时写完不补丁、直接作废，免得把过期的缓存连同新摘要一起记下来。
    /// </summary>
    public async Task<bool> IsFreshAsync(byte cat)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            if (!_lists.TryGetValue(cat, out var cached)) return false;
            KeyDigest? now = await _ble.GetKeyDigestAsync(cat).ConfigureAwait(false);
            return now is { } d && d.Matches(new KeyDigest(cached.Count, cached.Checksum));
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 本机写入成功后调用：把 <paramref name="change"/> 套到缓存上，并记下设备现在的摘要。
    /// 写入前缓存不新鲜、数量对不上预期、或校验和为 0（老固件）时作废该类缓存。
    /// 期间若有别的列表已经整批重读过，数量检查会对不上而作废（多读一次，不会错）。
    /// </summary>
    public async Task ApplyAsync(byte cat, bool wasFresh, KeyListChange change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            if (!wasFresh || !_lists.TryGetValue(cat, out var cached)) { Drop(cat, "写入前缓存与设备不一致"); return; }
            KeyDigest? after = await _ble.GetKeyDigestAsync(cat).ConfigureAwait(false);
            if (after is not { } now) { Drop(cat, "读不到写入后的摘要"); return; }
            var list = cached.Entries.ToList();
            bool contiguous = list.Count == cached.Count && list.Select((e, i) => e.Index == i).All(x => x);
            if (!contiguous) { Drop(cat, "缓存条目不连续"); return; }

            switch (change)
            {
                case KeyListChange.Added a:
                    byte idx = (byte)cached.Count;
                    if (now.Count != cached.Count + 1 || (a.ExpectedIndex is { } ei && ei != idx))
                    { Drop(cat, "新增后数量对不上"); return; }
                    list.Add(new KeyListEntry(idx, a.Name, a.Extra));
                    break;
                case KeyListChange.Deleted d:
                    if (now.Count != cached.Count - 1 || d.Index >= cached.Count) { Drop(cat, "删除后数量对不上"); return; }
                    int last = cached.Count - 1;
                    if (d.Index != last) list[d.Index] = list[last] with { Index = d.Index };
                    list.RemoveAt(last);
                    break;
                case KeyListChange.Renamed r:
                    if (now.Count != cached.Count || r.Index >= cached.Count) { Drop(cat, "改名后数量对不上"); return; }
                    list[r.Index] = list[r.Index] with { Name = r.Name, Extra = r.Extra ?? list[r.Index].Extra };
                    break;
            }
            if (now.Count > 0 && now.Checksum == 0) { Drop(cat, "设备不报校验和（老固件）"); return; }
            _lists[cat] = new CachedList(now.Count, now.Checksum, list);
            Save();
            _log.LogInformation("密钥列表缓存已就地更新：类别 {Cat}，{Count} 条（{Change}）", cat, now.Count, change.GetType().Name);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "更新密钥列表缓存失败，作废");
            Drop(cat, "异常");
        }
        finally { _gate.Release(); }
    }

    private void Drop(byte cat, string why)
    {
        if (_lists.Remove(cat))
        {
            Save();
            _log.LogInformation("密钥列表缓存作废：类别 {Cat}（{Why}），下次整批重读", cat, why);
        }
    }

    private async Task<KeyListEntry?> ReadEntryAsync(byte cat, byte idx)
    {
        if (cat == BleManager.CatOtp)
        {
            var ns = await _ble.ReadOtpNameServiceAsync(idx).ConfigureAwait(false);
            return ns is null ? null : new KeyListEntry(idx, ns.Value.Name, ns.Value.Service);
        }
        string? name = await _ble.ReadKeyNameAsync(cat, idx).ConfigureAwait(false);
        if (name is null) return null;
        if (cat != BleManager.CatSsh) return new KeyListEntry(idx, name, "");
        // SSH 行显示指纹（与 ssh-keygen -l 一致）；公钥读不到就算这条没读全，下次重读。
        byte[]? pub = await _ble.SshGetPubAsync(idx).ConfigureAwait(false);
        return pub is null ? null : new KeyListEntry(idx, name, BleManager.SshFingerprint(pub));
    }

    // ---- 持久化 ----

    private sealed record FileList(int Count, uint Checksum, List<FileEntry> Entries);
    private sealed record FileEntry(byte I, string N, string X);

    private void EnsureLoaded()
    {
        string? dir = _profiles.ActiveDir;
        if (dir == _loadedDir) return;
        _loadedDir = dir;
        _lists = new();
        if (dir is null) return;
        foreach (string legacy in LegacyFileNames)
        {
            try { File.Delete(Path.Combine(dir, legacy)); } catch { /* 删不掉不影响：不再读它 */ }
        }
        string path = Path.Combine(dir, FileName);
        try
        {
            if (!File.Exists(path)) return;
            var data = JsonSerializer.Deserialize<Dictionary<string, FileList>>(File.ReadAllText(path));
            if (data is null) return;
            foreach (var (k, v) in data)
                if (byte.TryParse(k, out byte cat) && v?.Entries is not null)
                    _lists[cat] = new CachedList(v.Count, v.Checksum,
                        v.Entries.Select(e => new KeyListEntry(e.I, e.N ?? "", e.X ?? "")).ToList());
        }
        catch (Exception ex)
        {
            // 坏文件当没有缓存：最多重读一次。
            _log.LogWarning(ex, "读取密钥列表缓存失败，忽略");
            _lists = new();
        }
    }

    private void Save()
    {
        if (_loadedDir is null) return;
        try
        {
            Directory.CreateDirectory(_loadedDir);
            var data = _lists.ToDictionary(kv => kv.Key.ToString(),
                kv => new FileList(kv.Value.Count, kv.Value.Checksum,
                    kv.Value.Entries.Select(e => new FileEntry(e.Index, e.Name, e.Extra)).ToList()));
            string path = Path.Combine(_loadedDir, FileName);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) { _log.LogWarning(ex, "写入密钥列表缓存失败（下次重读）"); }
    }
}
