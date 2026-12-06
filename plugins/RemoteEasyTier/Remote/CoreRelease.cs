using System.IO.Compression;
using System.Net;
using System.Text.Json;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Remote;

/// <summary>
/// EasyTier 官方 Linux 发布包：按服务器架构选包（与官方 install.sh 的对应关系相同），在本机下载并解压，
/// 再把 easytier-core / easytier-cli 上传到服务器（服务器不需要 curl、unzip，也不需要能访问 GitHub）。
/// </summary>
public static class CoreRelease
{
    public const string Repo = "EasyTier/EasyTier";

    /// <summary>直连 GitHub 失败时使用的下载代理（官方 install.sh 默认的 --gh-proxy）。</summary>
    public const string GhProxy = "https://ghfast.top/";

    /// <summary>
    /// <c>uname -m</c> → 发布包架构名：x86_64、aarch64、armv7(hf)、arm(hf)、mips、mipsel、ppc64le；不支持时为 null。
    /// <paramref name="hardFloat"/> 为 /proc/cpuinfo 的 Features 含 half（与 install.sh 相同）。
    /// </summary>
    public static string? MapArch(string machine, bool hardFloat)
    {
        var m = machine.Trim().ToLowerInvariant();
        if (m is "amd64" or "x86_64") return "x86_64";
        if (m is "arm64" or "aarch64" || m.Contains("armv8")) return "aarch64";
        if (m.Contains("armv7")) return hardFloat ? "armv7hf" : "armv7";
        if (m.Contains("arm")) return hardFloat ? "armhf" : "arm";
        if (m is "mips") return "mips";
        if (m is "mipsel") return "mipsel";
        if (m is "ppc64le" or "powerpc64le") return "ppc64le";
        return null;
    }

    /// <summary>发布包文件名，如 <c>easytier-linux-x86_64-v2.4.5.zip</c>。</summary>
    public static string AssetName(string arch, string tag) => $"easytier-linux-{arch}-{tag}.zip";

    public static string DownloadUrl(string arch, string tag) =>
        $"https://github.com/{Repo}/releases/download/{tag}/{AssetName(arch, tag)}";

    /// <summary>标签去掉开头的 v，与 <c>easytier-core --version</c> 比较用。</summary>
    public static string TagVersion(string tag) => tag.TrimStart('v', 'V');

    /// <summary>已安装的版本（如 2.4.5-1a2b3c4）是否就是该发布标签（v2.4.5）。</summary>
    public static bool IsSameVersion(string? installed, string tag)
    {
        if (string.IsNullOrWhiteSpace(installed)) return false;
        var v = TagVersion(tag);
        return installed == v || installed.StartsWith(v + "-", StringComparison.Ordinal) || installed.StartsWith(v + "+", StringComparison.Ordinal);
    }

    /// <summary>
    /// 从发布包中取出 easytier-core 与 easytier-cli（包内有一层 easytier-linux-&lt;arch&gt;/ 目录，按文件名查找）。
    /// </summary>
    public static (byte[] Core, byte[] Cli) Extract(Stream zip)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        byte[]? Read(string file)
        {
            var entry = archive.Entries.FirstOrDefault(e => e.Name == file);
            if (entry is null) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        var core = Read("easytier-core") ?? throw new RemoteOperationException(Tr("发布包中没有 easytier-core", "The release package has no easytier-core"));
        var cli = Read("easytier-cli") ?? throw new RemoteOperationException(Tr("发布包中没有 easytier-cli", "The release package has no easytier-cli"));
        return (core, cli);
    }

    // ---------------- 网络 ----------------

    private static HttpClient CreateClient(bool followRedirects = true)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = followRedirects }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EasyTierExt-RemoteEasyTier");
        return client;
    }

    /// <summary>最新发布的标签（如 v2.4.5）：先查 GitHub API，失败时读 releases/latest 的跳转地址。</summary>
    public static async Task<string> GetLatestTagAsync(CancellationToken ct)
    {
        try
        {
            using var client = CreateClient();
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("tag_name", out var t) && t.GetString() is { Length: > 0 } tag) return tag;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // API 限流或无法访问：改读网页跳转
        }
        foreach (var prefix in new[] { string.Empty, GhProxy })
        {
            try
            {
                using var client = CreateClient(followRedirects: false);
                using var resp = await client.GetAsync($"{prefix}https://github.com/{Repo}/releases/latest", ct).ConfigureAwait(false);
                if (TagFromLocation(resp.Headers.Location?.ToString()) is { } tag) return tag;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
            }
        }
        throw new RemoteOperationException(Tr("无法获取 EasyTier 最新版本，请检查本机网络", "Can't get the latest EasyTier version. Check this device's network connection"));
    }

    /// <summary>从 <c>…/releases/tag/v2.4.5</c> 跳转地址取出标签。</summary>
    public static string? TagFromLocation(string? location)
    {
        if (string.IsNullOrEmpty(location)) return null;
        const string marker = "/releases/tag/";
        int i = location.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) return null;
        var tag = Uri.UnescapeDataString(location[(i + marker.Length)..].Split('?', '#')[0].TrimEnd('/'));
        return tag.Length > 0 ? tag : null;
    }

    /// <summary>
    /// 下载发布包到 <paramref name="cacheDir"/>（已下载过的直接使用），直连失败时经 <see cref="GhProxy"/> 再试一次。
    /// </summary>
    public static async Task<string> DownloadAsync(string arch, string tag, string cacheDir, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, AssetName(arch, tag));
        if (File.Exists(path)) return path;
        var url = DownloadUrl(arch, tag);
        Exception? last = null;
        foreach (var candidate in new[] { url, GhProxy + url })
        {
            try
            {
                using var client = CreateClient();
                client.Timeout = TimeSpan.FromMinutes(5);
                using var resp = await client.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotFound) throw new RemoteOperationException(Tr($"{tag} 没有 {arch} 架构的发布包", $"{tag} has no release package for {arch}"));
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                var tmp = path + ".part";
                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = File.Create(tmp))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        done += n;
                        if (total > 0) progress?.Report(done * 100.0 / total);
                    }
                }
                File.Move(tmp, path, overwrite: true);
                return path;
            }
            catch (RemoteOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw new RemoteOperationException(Tr($"下载 EasyTier {tag} 失败：{last?.Message}", $"Failed to download EasyTier {tag}: {last?.Message}"));
    }
}
