using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using SingBoxWinUI.Helpers;

namespace SingBoxWinUI.Services;

/// <summary>备份包内的跨端同步清单（sync_manifest.json）。</summary>
public sealed class SyncManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("revision")]
    public int Revision { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public string UpdatedAt { get; set; } = string.Empty;

    [JsonPropertyName("sourceDevice")]
    public string SourceDevice { get; set; } = "windows";

    [JsonPropertyName("sharedHash")]
    public string SharedHash { get; set; } = string.Empty;
}

/// <summary>仅存本地的同步基线状态（Core\sync_state.json，严禁打入 zip）。</summary>
public sealed class SyncState
{
    [JsonPropertyName("lastSyncedEtag")]
    public string? LastSyncedEtag { get; set; }

    [JsonPropertyName("lastSyncedRevision")]
    public int LastSyncedRevision { get; set; }

    [JsonPropertyName("lastSyncedSharedHash")]
    public string LastSyncedSharedHash { get; set; } = string.Empty;

    [JsonPropertyName("lastSyncedAt")]
    public string LastSyncedAt { get; set; } = string.Empty;
}

/// <summary>云端备份文件探测结果（HEAD / PROPFIND）。</summary>
public sealed record WebDavRemoteProbeResult(
    bool Exists,
    string? Etag,
    DateTimeOffset? LastModified,
    long? ContentLength);

/// <summary>只读 WebDAV 连通性测试结果。</summary>
public sealed record WebDavConnectionTestResult(
    bool DirectoryCreated,
    WebDavRemoteProbeResult RemoteBackup);

/// <summary>云端备份下载结果（含响应 ETag 与包内清单）。</summary>
public sealed record WebDavDownloadResult(
    byte[] Payload,
    string? Etag,
    SyncManifest? Manifest);

/// <summary>手动上传前的云端冲突检测结果。</summary>
public sealed record WebDavConflictCheckResult(
    bool HasConflict,
    bool RemoteExists,
    int SuggestedNextRevision,
    string? RemoteSourceDevice = null,
    string? RemoteUpdatedAt = null,
    DateTimeOffset? RemoteLastModified = null);

/// <summary>启动自动 WebDAV 备份的执行结果分类。</summary>
public enum AutoBackupStatus
{
    Uploaded,
    SkippedNoChanges,
    SkippedRemoteNewer,
    Failed,
}

/// <summary>启动自动 WebDAV 备份编排结果。</summary>
public sealed record AutoBackupResult(
    AutoBackupStatus Status,
    int Revision = 0,
    int PayloadBytes = 0,
    string? TargetUrl = null,
    string? RemoteSourceDevice = null,
    string? RemoteUpdatedAt = null,
    DateTimeOffset? RemoteLastModified = null,
    string? ErrorMessage = null);

/// <summary>
/// 备份与恢复：把 Core\ 下所有配置打成一个 zip，支持本地文件与 WebDAV。
/// 与 Android 端（ABox）共用 singbox-backup-latest.zip，遵守跨端无损与先检后推契约。
/// 刻意不打包 sing-box.exe / cache.db / running_config.json / sync_state.json。
/// </summary>
public sealed class BackupRestoreService
{
    public const string LatestFileName = "singbox-backup-latest.zip";
    public const string ManifestFileName = "sync_manifest.json";
    public const string SyncStateFileName = "sync_state.json";
    public const string SharedSettingsLogicalPath = "__shared_settings__";

    private const string DeviceName = "windows";

    private const string PropFindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<D:propfind xmlns:D=\"DAV:\"><D:prop>" +
        "<D:getetag/><D:getlastmodified/><D:getcontentlength/>" +
        "</D:prop></D:propfind>";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] RootFiles =
    {
        "app_settings.json",
        "android_settings.json",
        "profiles.json",
        "mixin_pre.json",
        "mixin_post.json",
        "config.json",
    };

    /// <summary>
    /// 参与 sharedHash 的 app_settings.json 跨端共享字段（已按 StringComparer.Ordinal 升序排列）。
    /// 仅改动 Windows 专属字段（如 IsSystemProxyEnabled / LastCoreRunning）不会触发无意义同步。
    /// </summary>
    private static readonly string[] SharedSettingKeys =
    {
        "ActiveProfileId",
        "AutoTestDelay",
        "AutoTestDelayIntervalMinutes",
        "AutoUpdateRuleSets",
        "ClashMode",
        "EnableIpv6",
        "EnablePostMixin",
        "EnablePreMixin",
        "Language",
        "LastSelectedNodes",
        "RuleSetBaseUrl",
        "RuleSetUpdateIntervalHours",
        "SpeedTestUrl",
        "UnifiedDelay",
    };

    /// <summary>参与 sharedHash 的根目录业务配置文件（除 app_settings.json 外）。</summary>
    private static readonly string[] SharedHashRootFiles =
    {
        "android_settings.json",
        "config.json",
        "mixin_post.json",
        "mixin_pre.json",
        "profiles.json",
    };

    private readonly string _coreDirectory;
    private readonly string _syncStatePath;

    public BackupRestoreService(string coreDirectory)
    {
        _coreDirectory = coreDirectory;
        _syncStatePath = Path.Combine(coreDirectory, SyncStateFileName);
    }

    /// <summary>
    /// 计算当前 Core\ 的跨端一致性 sharedHash（64 位小写 SHA-256 hex）。
    /// 算法与 Android 端 100% 对齐：逻辑路径按 Ordinal 升序，每条写入
    /// "&lt;logicalPath&gt;\n&lt;byteLength&gt;\n" + 内容字节 + "\n"。
    /// </summary>
    public string ComputeSharedHash()
    {
        var entries = new List<(string LogicalPath, byte[] Bytes)>();

        var sharedSettingsBytes = BuildCanonicalSharedSettingsBytes();
        if (sharedSettingsBytes is not null)
        {
            entries.Add((SharedSettingsLogicalPath, sharedSettingsBytes));
        }

        foreach (var file in SharedHashRootFiles)
        {
            var full = Path.Combine(_coreDirectory, file);
            if (File.Exists(full))
            {
                entries.Add((file, File.ReadAllBytes(full)));
            }
        }

        var profilesDirectory = Path.Combine(_coreDirectory, "profiles");
        if (Directory.Exists(profilesDirectory))
        {
            var profileFiles = Directory.EnumerateFiles(profilesDirectory, "*.json")
                .Select(path => (LogicalPath: "profiles/" + Path.GetFileName(path), FullPath: path))
                .OrderBy(item => item.LogicalPath, StringComparer.Ordinal);

            foreach (var item in profileFiles)
            {
                entries.Add((item.LogicalPath, File.ReadAllBytes(item.FullPath)));
            }
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.LogicalPath, b.LogicalPath));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var newline = new byte[] { (byte)'\n' };

        foreach (var (logicalPath, bytes) in entries)
        {
            var header = $"{logicalPath}\n{bytes.Length.ToString(CultureInfo.InvariantCulture)}\n";
            hasher.AppendData(Utf8NoBom.GetBytes(header));
            hasher.AppendData(bytes);
            hasher.AppendData(newline);
        }

        return ToLowerHex(hasher.GetHashAndReset());
    }

    /// <summary>生成新的跨端同步清单。</summary>
    public SyncManifest BuildManifest(int? revision = null)
    {
        var resolvedRevision = revision is > 0
            ? revision.Value
            : Math.Max(LoadSyncState()?.LastSyncedRevision ?? 0, 0) + 1;

        return new SyncManifest
        {
            SchemaVersion = 1,
            Revision = resolvedRevision,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
            SourceDevice = DeviceName,
            SharedHash = ComputeSharedHash(),
        };
    }

    /// <summary>生成备份包字节流（自动附带 sync_manifest.json，绝不含 sync_state.json）。</summary>
    public byte[] CreateBackup(int? revision = null) => CreateBackup(BuildManifest(revision));

    /// <summary>使用指定清单生成备份包字节流。</summary>
    public byte[] CreateBackup(SyncManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        using var buffer = new MemoryStream();

        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var relative in EnumerateBackupFiles())
            {
                var full = Path.Combine(_coreDirectory, relative);
                var entry = archive.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.Optimal);

                using var entryStream = entry.Open();
                using var source = File.OpenRead(full);
                source.CopyTo(entryStream);
            }

            var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
            using (var manifestStream = manifestEntry.Open())
            {
                var manifestBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(manifest, ManifestJsonOptions));
                manifestStream.Write(manifestBytes, 0, manifestBytes.Length);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>从备份包流中读取 sync_manifest.json；旧版备份包或无法解析时返回 null。</summary>
    public static SyncManifest? TryReadManifest(Stream zipStream)
    {
        try
        {
            if (zipStream.CanSeek)
            {
                zipStream.Position = 0;
            }

            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), ManifestFileName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return null;
            }

            using var entryStream = entry.Open();
            return JsonSerializer.Deserialize<SyncManifest>(entryStream, ManifestJsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (zipStream.CanSeek)
            {
                zipStream.Position = 0;
            }
        }
    }

    /// <summary>从备份包字节数组中读取 sync_manifest.json；旧版备份包返回 null。</summary>
    public static SyncManifest? TryReadManifest(byte[] zipBytes)
    {
        using var stream = new MemoryStream(zipBytes, writable: false);
        return TryReadManifest(stream);
    }

    /// <summary>解压覆盖到 Core\，返回恢复的文件数。向后兼容不含 sync_manifest.json / android_settings.json 的旧包。</summary>
    public int Restore(Stream zipStream)
    {
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var root = Path.GetFullPath(_coreDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var count = 0;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue; // 目录项
            }

            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));

            // 防 zip-slip：解压目标必须仍在 Core\ 内（元数据条目同样先做路径校验）
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(destination, root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"备份包包含非法路径：{entry.FullName}");
            }

            var normalizedEntry = entry.FullName.Replace('\\', '/');
            if (string.Equals(normalizedEntry, ManifestFileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedEntry, SyncStateFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue; // sync_manifest.json 仅作归档元数据；sync_state.json 为本机基线绝不被包覆盖
            }

            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            entry.ExtractToFile(destination, overwrite: true);
            count++;
        }

        return count;
    }

    /// <summary>校验字节流是不是一个合法 zip。</summary>
    public static bool IsValidZip(Stream stream)
    {
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return archive.Entries.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- 本机同步基线（Core\sync_state.json）----

    /// <summary>读取本机同步基线；文件不存在或损坏时静默返回 null，绝不阻断启动。</summary>
    public SyncState? LoadSyncState()
    {
        try
        {
            if (!File.Exists(_syncStatePath))
            {
                return null;
            }

            var json = File.ReadAllText(_syncStatePath, Utf8NoBom);
            return JsonSerializer.Deserialize<SyncState>(json, ManifestJsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>记录最近一次成功同步（上传或恢复）后的本机基线状态。</summary>
    public void RecordSyncedState(string? etag, SyncManifest? manifest, string? overrideSharedHash = null)
    {
        try
        {
            var sharedHash = !string.IsNullOrWhiteSpace(overrideSharedHash)
                ? overrideSharedHash
                : !string.IsNullOrWhiteSpace(manifest?.SharedHash)
                    ? manifest.SharedHash
                    : ComputeSharedHash();

            var state = new SyncState
            {
                LastSyncedEtag = string.IsNullOrWhiteSpace(etag) ? null : etag.Trim(),
                LastSyncedRevision = manifest is { Revision: > 0 } ? manifest.Revision : 0,
                LastSyncedSharedHash = sharedHash,
                LastSyncedAt = DateTimeOffset.UtcNow.ToString("O"),
            };

            AtomicFileHelper.WriteAllTextUtf8(_syncStatePath, JsonSerializer.Serialize(state, ManifestJsonOptions));
        }
        catch (Exception)
        {
            // 落盘失败静默降级为无基线，不得阻断业务流程
        }
    }

    // ---- WebDAV ----

    /// <summary>
    /// 只读连通性探测：验证认证与目录可达性（目录 404 时可 MKCOL 创建），
    /// 并探测云端是否已有备份，严禁 PUT 覆盖 singbox-backup-latest.zip。
    /// </summary>
    public async Task<WebDavConnectionTestResult> WebDavTestConnectionAsync(AppSettings settings, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(settings);
        using var http = CreateClient(settings);

        var directoryCreated = false;
        using var propfind = CreatePropFindRequest(baseUrl + "/");
        using var response = await http.SendAsync(propfind, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            using var mkcol = new HttpRequestMessage(new HttpMethod("MKCOL"), baseUrl + "/");
            using var mkcolResponse = await http.SendAsync(mkcol, ct).ConfigureAwait(false);
            mkcolResponse.EnsureSuccessStatusCode();
            directoryCreated = true;
        }
        else if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            using var options = new HttpRequestMessage(HttpMethod.Options, baseUrl + "/");
            using var optionsResponse = await http.SendAsync(options, ct).ConfigureAwait(false);
            optionsResponse.EnsureSuccessStatusCode();
        }
        else
        {
            response.EnsureSuccessStatusCode();
        }

        var remoteProbe = directoryCreated
            ? new WebDavRemoteProbeResult(Exists: false, Etag: null, LastModified: null, ContentLength: null)
            : await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);

        return new WebDavConnectionTestResult(directoryCreated, remoteProbe);
    }

    /// <summary>
    /// 探测云端 singbox-backup-latest.zip 的元数据（ETag / Last-Modified / ContentLength）。
    /// 优先 HEAD；遇到 405/501 或缺少 ETag 时自动回退到 PROPFIND（Depth: 0）。
    /// </summary>
    public async Task<WebDavRemoteProbeResult> WebDavProbeRemoteAsync(AppSettings settings, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(settings);
        using var http = CreateClient(settings);
        return await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 手动上传前检查云端是否存在较新或未知来源的备份，并计算建议递增 revision。
    /// </summary>
    public async Task<WebDavConflictCheckResult> CheckRemoteConflictAsync(AppSettings settings, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(settings);
        using var http = CreateClient(settings);

        var probe = await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);
        var state = LoadSyncState();
        var localRevision = Math.Max(state?.LastSyncedRevision ?? 0, 0);

        if (!probe.Exists)
        {
            return new WebDavConflictCheckResult(
                HasConflict: false,
                RemoteExists: false,
                SuggestedNextRevision: localRevision + 1);
        }

        if (state is null)
        {
            var peeked = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
            var nextRev = Math.Max(localRevision, peeked?.Revision ?? 0) + 1;
            return new WebDavConflictCheckResult(
                HasConflict: true,
                RemoteExists: true,
                SuggestedNextRevision: nextRev,
                RemoteSourceDevice: peeked?.SourceDevice,
                RemoteUpdatedAt: peeked?.UpdatedAt,
                RemoteLastModified: probe.LastModified);
        }

        if (!string.IsNullOrWhiteSpace(probe.Etag) && !string.IsNullOrWhiteSpace(state.LastSyncedEtag))
        {
            if (EtagsEqual(probe.Etag, state.LastSyncedEtag))
            {
                return new WebDavConflictCheckResult(
                    HasConflict: false,
                    RemoteExists: true,
                    SuggestedNextRevision: localRevision + 1,
                    RemoteLastModified: probe.LastModified);
            }

            var peeked = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
            var nextRev = Math.Max(localRevision, peeked?.Revision ?? 0) + 1;
            return new WebDavConflictCheckResult(
                HasConflict: true,
                RemoteExists: true,
                SuggestedNextRevision: nextRev,
                RemoteSourceDevice: peeked?.SourceDevice,
                RemoteUpdatedAt: peeked?.UpdatedAt,
                RemoteLastModified: probe.LastModified);
        }

        // 缺少 ETag 时拉取云端包比对 manifest
        var remoteManifest = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
        var manifestChanged = remoteManifest is null
            || remoteManifest.Revision > state.LastSyncedRevision
            || !string.Equals(remoteManifest.SharedHash, state.LastSyncedSharedHash, StringComparison.OrdinalIgnoreCase);

        var suggestedRevision = Math.Max(localRevision, remoteManifest?.Revision ?? 0) + 1;
        return new WebDavConflictCheckResult(
            HasConflict: manifestChanged,
            RemoteExists: true,
            SuggestedNextRevision: suggestedRevision,
            RemoteSourceDevice: remoteManifest?.SourceDevice,
            RemoteUpdatedAt: remoteManifest?.UpdatedAt,
            RemoteLastModified: probe.LastModified);
    }

    /// <summary>
    /// 启动期安全自动上传编排（先检后推，绝不盲目覆盖另一端新改动）。
    /// </summary>
    public async Task<AutoBackupResult> TryAutoWebDavBackupAsync(AppSettings settings, CancellationToken ct = default)
    {
        try
        {
            var baseUrl = NormalizeUrl(settings);
            var localHash = ComputeSharedHash();
            var state = LoadSyncState();

            using var http = CreateClient(settings);
            var probe = await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);

            // 1. 云端尚无备份（404）：首次上传 revision = 1
            if (!probe.Exists)
            {
                var manifest = new SyncManifest
                {
                    SchemaVersion = 1,
                    Revision = 1,
                    UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
                    SourceDevice = DeviceName,
                    SharedHash = localHash,
                };
                var payload = CreateBackup(manifest);
                var (targetUrl, etag) = await PutBackupCoreAsync(http, baseUrl, payload, ct).ConfigureAwait(false);
                RecordSyncedState(etag, manifest, localHash);

                return new AutoBackupResult(
                    AutoBackupStatus.Uploaded,
                    Revision: manifest.Revision,
                    PayloadBytes: payload.Length,
                    TargetUrl: targetUrl);
            }

            // 2. 云端存在，但本机无基线（首次配置 / 重装 / 换新机）：严禁盲目覆盖
            if (state is null)
            {
                var remoteManifest = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
                return new AutoBackupResult(
                    AutoBackupStatus.SkippedRemoteNewer,
                    Revision: remoteManifest?.Revision ?? 0,
                    RemoteSourceDevice: remoteManifest?.SourceDevice,
                    RemoteUpdatedAt: remoteManifest?.UpdatedAt,
                    RemoteLastModified: probe.LastModified);
            }

            // 3. 云端存在且本机有基线：优先用 ETag 判断云端是否变更
            var nextRevision = Math.Max(state.LastSyncedRevision, 0) + 1;

            if (!string.IsNullOrWhiteSpace(probe.Etag) && !string.IsNullOrWhiteSpace(state.LastSyncedEtag))
            {
                if (!EtagsEqual(probe.Etag, state.LastSyncedEtag))
                {
                    var remoteManifest = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
                    return new AutoBackupResult(
                        AutoBackupStatus.SkippedRemoteNewer,
                        Revision: remoteManifest?.Revision ?? 0,
                        RemoteSourceDevice: remoteManifest?.SourceDevice,
                        RemoteUpdatedAt: remoteManifest?.UpdatedAt,
                        RemoteLastModified: probe.LastModified);
                }
            }
            else
            {
                // 服务端未提供 ETag 或旧基线缺 ETag：拉取远端包校验 sync_manifest.json
                var remoteManifest = await TryPeekRemoteManifestAsync(http, baseUrl, ct).ConfigureAwait(false);
                if (remoteManifest is null
                    || remoteManifest.Revision > state.LastSyncedRevision
                    || !string.Equals(remoteManifest.SharedHash, state.LastSyncedSharedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return new AutoBackupResult(
                        AutoBackupStatus.SkippedRemoteNewer,
                        Revision: remoteManifest?.Revision ?? 0,
                        RemoteSourceDevice: remoteManifest?.SourceDevice,
                        RemoteUpdatedAt: remoteManifest?.UpdatedAt,
                        RemoteLastModified: probe.LastModified);
                }

                nextRevision = Math.Max(state.LastSyncedRevision, remoteManifest.Revision) + 1;
            }

            // 4. 云端未变且本地共享配置无实质改动：跳过上传
            if (string.Equals(localHash, state.LastSyncedSharedHash, StringComparison.OrdinalIgnoreCase))
            {
                return new AutoBackupResult(
                    AutoBackupStatus.SkippedNoChanges,
                    Revision: state.LastSyncedRevision);
            }

            // 5. 云端未变且本地有实质改动：递增 revision 上传并刷新 sync_state.json
            var nextManifest = new SyncManifest
            {
                SchemaVersion = 1,
                Revision = nextRevision,
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
                SourceDevice = DeviceName,
                SharedHash = localHash,
            };
            var nextPayload = CreateBackup(nextManifest);
            var (uploadedUrl, uploadedEtag) = await PutBackupCoreAsync(http, baseUrl, nextPayload, ct).ConfigureAwait(false);
            RecordSyncedState(uploadedEtag, nextManifest, localHash);

            return new AutoBackupResult(
                AutoBackupStatus.Uploaded,
                Revision: nextManifest.Revision,
                PayloadBytes: nextPayload.Length,
                TargetUrl: uploadedUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AutoBackupResult(AutoBackupStatus.Failed, ErrorMessage: ex.Message);
        }
    }

    /// <summary>上传备份包到 WebDAV，并在成功后自动刷新本机 sync_state.json。</summary>
    public async Task<string> WebDavBackupAsync(AppSettings settings, byte[] payload, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(settings);
        using var http = CreateClient(settings);

        var (targetUrl, etag) = await PutBackupCoreAsync(http, baseUrl, payload, ct).ConfigureAwait(false);
        var manifest = TryReadManifest(payload);
        RecordSyncedState(etag, manifest);

        return targetUrl;
    }

    /// <summary>从 WebDAV 下载备份包并附带响应 ETag 与包内 manifest。</summary>
    public async Task<WebDavDownloadResult> WebDavDownloadWithMetadataAsync(AppSettings settings, CancellationToken ct = default)
    {
        var baseUrl = NormalizeUrl(settings);

        using var http = CreateClient(settings);
        using var response = await http.GetAsync($"{baseUrl}/{LatestFileName}", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var etag = ExtractEtag(response.Headers);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        using var check = new MemoryStream(bytes, writable: false);
        if (!IsValidZip(check))
        {
            throw new InvalidDataException("云端文件不是合法的备份包（zip）");
        }

        if (string.IsNullOrWhiteSpace(etag))
        {
            try
            {
                var probe = await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);
                etag = probe.Etag;
            }
            catch (Exception)
            {
                // 补采 ETag 失败不影响恢复
            }
        }

        var manifest = TryReadManifest(bytes);
        return new WebDavDownloadResult(bytes, etag, manifest);
    }

    /// <summary>从 WebDAV 下载备份包字节数组（保留向后兼容签名）。</summary>
    public async Task<byte[]> WebDavDownloadAsync(AppSettings settings, CancellationToken ct = default)
    {
        var result = await WebDavDownloadWithMetadataAsync(settings, ct).ConfigureAwait(false);
        return result.Payload;
    }

    /// <summary>比较两个 ETag 是否等价（忽略首尾空白、弱标签前缀 W/ 与外层引号）。</summary>
    public static bool EtagsEqual(string? left, string? right)
    {
        var a = NormalizeEtagForComparison(left);
        var b = NormalizeEtagForComparison(right);
        return !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static async Task<(string TargetUrl, string? Etag)> PutBackupCoreAsync(
        HttpClient http,
        string baseUrl,
        byte[] payload,
        CancellationToken ct)
    {
        // 目录不存在时先建；已存在/不允许都会返回非 2xx，这里忽略
        try
        {
            using var mkcol = new HttpRequestMessage(new HttpMethod("MKCOL"), baseUrl + "/");
            using var mkcolResponse = await http.SendAsync(mkcol, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 目录已存在等情况，继续尝试 PUT
        }

        var targetUrl = $"{baseUrl}/{LatestFileName}";
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");

        using var response = await http.PutAsync(targetUrl, content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var etag = ExtractEtag(response.Headers);
        if (string.IsNullOrWhiteSpace(etag))
        {
            // 部分 WebDAV 服务端 PUT 201/204 不回传 ETag，补发一次 HEAD/PROPFIND 获取
            try
            {
                var probe = await ProbeRemoteCoreAsync(http, baseUrl, ct).ConfigureAwait(false);
                etag = probe.Etag;
            }
            catch (Exception)
            {
                // 补采失败不阻断本次上传结果
            }
        }

        return (targetUrl, etag);
    }

    private static async Task<WebDavRemoteProbeResult> ProbeRemoteCoreAsync(
        HttpClient http,
        string baseUrl,
        CancellationToken ct)
    {
        var targetUrl = $"{baseUrl}/{LatestFileName}";
        bool headSucceeded = false;
        string? etag = null;
        DateTimeOffset? lastModified = null;
        long? contentLength = null;

        using (var head = new HttpRequestMessage(HttpMethod.Head, targetUrl))
        using (var headResponse = await http.SendAsync(head, ct).ConfigureAwait(false))
        {
            if (headResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return new WebDavRemoteProbeResult(Exists: false, Etag: null, LastModified: null, ContentLength: null);
            }

            if (headResponse.IsSuccessStatusCode)
            {
                headSucceeded = true;
                etag = ExtractEtag(headResponse.Headers);
                lastModified = headResponse.Content.Headers.LastModified;
                contentLength = headResponse.Content.Headers.ContentLength;

                if (!string.IsNullOrWhiteSpace(etag))
                {
                    return new WebDavRemoteProbeResult(Exists: true, etag, lastModified, contentLength);
                }
            }
            else if (headResponse.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
            {
                headResponse.EnsureSuccessStatusCode();
            }
        }

        // HEAD 返回 405/501 或成功但未带 ETag 时，回退 PROPFIND（Depth: 0）
        using var propfind = CreatePropFindRequest(targetUrl);
        using var propResponse = await http.SendAsync(propfind, ct).ConfigureAwait(false);

        if (propResponse.StatusCode == HttpStatusCode.NotFound)
        {
            return new WebDavRemoteProbeResult(Exists: false, Etag: null, LastModified: null, ContentLength: null);
        }

        if (!propResponse.IsSuccessStatusCode)
        {
            if (headSucceeded)
            {
                return new WebDavRemoteProbeResult(Exists: true, etag, lastModified, contentLength);
            }

            propResponse.EnsureSuccessStatusCode();
        }

        var xmlText = await propResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var (propEtag, propLastModified, propLength) = ParsePropFindResponse(xmlText);

        return new WebDavRemoteProbeResult(
            Exists: true,
            Etag: !string.IsNullOrWhiteSpace(propEtag) ? propEtag : etag,
            LastModified: propLastModified ?? lastModified,
            ContentLength: propLength ?? contentLength);
    }

    private static async Task<SyncManifest?> TryPeekRemoteManifestAsync(
        HttpClient http,
        string baseUrl,
        CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync($"{baseUrl}/{LatestFileName}", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return TryReadManifest(bytes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static HttpRequestMessage CreatePropFindRequest(string url)
    {
        var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), url);
        request.Headers.Add("Depth", "0");
        request.Content = new StringContent(PropFindBody, Utf8NoBom, "application/xml");
        return request;
    }

    private static (string? Etag, DateTimeOffset? LastModified, long? ContentLength) ParsePropFindResponse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return (null, null, null);
        }

        try
        {
            var doc = XDocument.Parse(xml);
            string? etag = null;
            DateTimeOffset? lastModified = null;
            long? contentLength = null;

            foreach (var element in doc.Descendants())
            {
                var name = element.Name.LocalName;
                if (etag is null && string.Equals(name, "getetag", StringComparison.OrdinalIgnoreCase))
                {
                    var value = element.Value.Trim();
                    if (!string.IsNullOrEmpty(value))
                    {
                        etag = value;
                    }
                }
                else if (lastModified is null && string.Equals(name, "getlastmodified", StringComparison.OrdinalIgnoreCase))
                {
                    if (DateTimeOffset.TryParse(element.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        lastModified = parsed;
                    }
                }
                else if (contentLength is null && string.Equals(name, "getcontentlength", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(element.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLength))
                    {
                        contentLength = parsedLength;
                    }
                }
            }

            return (etag, lastModified, contentLength);
        }
        catch (Exception)
        {
            return (null, null, null);
        }
    }

    private static string? ExtractEtag(HttpResponseHeaders headers)
    {
        if (headers.ETag is not null)
        {
            return headers.ETag.ToString().Trim();
        }

        if (headers.TryGetValues("ETag", out var values))
        {
            var first = values.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(first))
            {
                return first;
            }
        }

        return null;
    }

    private static string NormalizeEtagForComparison(string? etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
        {
            return string.Empty;
        }

        var trimmed = etag.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..].Trim();
        }

        return trimmed.Trim('"');
    }

    private byte[]? BuildCanonicalSharedSettingsBytes()
    {
        var settingsPath = Path.Combine(_coreDirectory, "app_settings.json");
        if (!File.Exists(settingsPath))
        {
            return null;
        }

        try
        {
            var rawBytes = File.ReadAllBytes(settingsPath);
            using var document = JsonDocument.Parse(rawBytes, JsonDefaults.DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
            {
                writer.WriteStartObject();
                foreach (var key in SharedSettingKeys)
                {
                    if (document.RootElement.TryGetProperty(key, out var prop))
                    {
                        writer.WritePropertyName(key);
                        WriteCanonicalJsonElement(writer, prop);
                    }
                }

                writer.WriteEndObject();
            }

            return buffer.WrittenSpan.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal);
                foreach (var prop in properties)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalJsonElement(writer, prop.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static string ToLowerHex(byte[] bytes)
    {
        const string HexAlphabet = "0123456789abcdef";
        return string.Create(bytes.Length * 2, bytes, static (chars, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var b = src[i];
                chars[i * 2] = HexAlphabet[b >> 4];
                chars[(i * 2) + 1] = HexAlphabet[b & 0xF];
            }
        });
    }

    private static string NormalizeUrl(AppSettings settings)
    {
        var url = settings.WebDavUrl?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException("尚未配置 WebDAV 地址");
        }

        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        return url.TrimEnd('/');
    }

    private static HttpClient CreateClient(AppSettings settings)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        if (!string.IsNullOrEmpty(settings.WebDavUsername))
        {
            var raw = $"{settings.WebDavUsername}:{settings.WebDavPassword}";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)));
        }

        return client;
    }

    private IEnumerable<string> EnumerateBackupFiles()
    {
        foreach (var file in RootFiles)
        {
            if (File.Exists(Path.Combine(_coreDirectory, file)))
            {
                yield return file;
            }
        }

        var profilesDirectory = Path.Combine(_coreDirectory, "profiles");
        if (!Directory.Exists(profilesDirectory))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(profilesDirectory, "*.json")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            yield return Path.Combine("profiles", Path.GetFileName(path));
        }
    }
}
