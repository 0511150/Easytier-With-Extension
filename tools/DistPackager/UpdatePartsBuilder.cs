using System.Security.Cryptography;
using System.Text;
using EasyTierExt.Contracts.Update;

namespace DistPackager;

/// <summary>
/// 增量更新包：从完整包的同一份目录生成 app / runtime / core 三个包与该平台的 update.json，
/// 包内路径与完整包一致（含同样的根目录前缀），客户端叠加解压后即完整包的结构。
/// 文件归属与指纹规则见 <see cref="UpdatePackages"/>（与客户端共用）。
/// </summary>
public static class UpdatePartsBuilder
{
    /// <summary>写入程序目录的 install-manifest.json（打包完整包之前调用，随包发布）。</summary>
    public static InstallManifest WriteInstallManifest(string baseDir, string rid, string version)
    {
        var manifest = InstallManifest.Create(baseDir, version, rid);
        manifest.Write(baseDir);
        return manifest;
    }

    /// <param name="inputDir">打包完整包时的输入目录。</param>
    /// <param name="baseSubdir">程序目录（含 EasyTierClient 的目录）相对 <paramref name="inputDir"/> 的路径；Windows / Linux 为空，macOS 为 "&lt;名称&gt;.app/Contents/MacOS"。</param>
    /// <param name="rootPrefix">完整包内的根目录名（Linux tar.gz 的 --root）；没有时为 null。</param>
    /// <param name="baseUrl">附件下载地址前缀（以 / 结尾），默认为更新仓库 v&lt;版本&gt; 标签。</param>
    public static UpdateManifest Build(string inputDir, string baseSubdir, string rid, string version, string outputDir, string? rootPrefix, string? baseUrl)
    {
        version = version.Trim().TrimStart('v', 'V');
        baseUrl ??= UpdatePackages.ReleaseAssetUrl($"v{version}", string.Empty);
        if (!baseUrl.EndsWith('/')) baseUrl += "/";

        string input = Path.GetFullPath(inputDir);
        string sub = (baseSubdir ?? string.Empty).Replace('\\', '/').Trim('/');
        string baseDir = sub.Length == 0 ? input : Path.Combine(input, sub);
        var deps = UpdatePackages.FindDepsJson(baseDir)
            ?? throw new FileNotFoundException("程序目录中找不到 *.deps.json。", baseDir);
        var runtimeFiles = UpdatePackages.ReadRuntimeFiles(deps);
        if (runtimeFiles.Count == 0) throw new InvalidDataException($"{deps} 中没有 runtimepack 项。");

        Directory.CreateDirectory(outputDir);
        string stage = Path.Combine(outputDir, ".parts");
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        var stageDirs = new Dictionary<UpdateComponent, string>
        {
            [UpdateComponent.App] = Path.Combine(stage, "app"),
            [UpdateComponent.Runtime] = Path.Combine(stage, "runtime"),
            [UpdateComponent.Core] = Path.Combine(stage, "core")
        };
        var hashes = new Dictionary<UpdateComponent, List<ComponentFile>>
        {
            [UpdateComponent.App] = [],
            [UpdateComponent.Runtime] = [],
            [UpdateComponent.Core] = []
        };

        try
        {
            foreach (string rel in UpdatePackages.EnumerateRelativeFiles(input))
            {
                // 程序目录之外的文件（macOS 的 Info.plist、图标）属于主程序
                var component = UpdateComponent.App;
                if (sub.Length == 0 || rel.StartsWith(sub + "/", StringComparison.Ordinal))
                {
                    var relToBase = sub.Length == 0 ? rel : rel[(sub.Length + 1)..];
                    component = UpdatePackages.Classify(relToBase, runtimeFiles);
                    if (component != UpdateComponent.App)
                    {
                        hashes[component].Add(new ComponentFile(relToBase, UpdatePackages.ComputeFileSha256(Path.Combine(input, rel))));
                    }
                }
                string dest = Path.Combine(stageDirs[component], rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(input, rel), dest, overwrite: true);
            }
            if (hashes[UpdateComponent.Runtime].Count == 0) throw new InvalidDataException("没有找到 .NET 运行时文件。");
            if (hashes[UpdateComponent.Core].Count == 0) throw new InvalidDataException("没有找到 core/ 下的核心文件。");

            string runtimeFp = UpdatePackages.ComputeFingerprint(hashes[UpdateComponent.Runtime]);
            string coreFp = UpdatePackages.ComputeFingerprint(hashes[UpdateComponent.Core]);
            bool linux = rid.StartsWith("linux-", StringComparison.OrdinalIgnoreCase);

            string appName = UpdatePackages.AppPackageName(rid, version, linux ? ".tar.gz" : ".zip");
            string runtimeName = UpdatePackages.RuntimePackageName(rid, runtimeFp);
            string coreName = UpdatePackages.CorePackageName(rid, coreFp);

            string appPath = Path.Combine(outputDir, appName);
            if (linux) TarPackager.Create(stageDirs[UpdateComponent.App], appPath, rootPrefix);
            else ZipPackager.Create(stageDirs[UpdateComponent.App], appPath, rootPrefix);
            string runtimePath = Path.Combine(outputDir, runtimeName);
            ZipPackager.Create(stageDirs[UpdateComponent.Runtime], runtimePath, rootPrefix);
            string corePath = Path.Combine(outputDir, coreName);
            ZipPackager.Create(stageDirs[UpdateComponent.Core], corePath, rootPrefix);

            var manifest = new UpdateManifest { Version = version };
            manifest.Rids[rid] = new UpdateRidPackages
            {
                App = Ref(appPath, baseUrl, null),
                Runtime = Ref(runtimePath, baseUrl, runtimeFp),
                Core = Ref(corePath, baseUrl, coreFp)
            };
            File.WriteAllText(Path.Combine(outputDir, UpdatePackages.UpdateManifestFileName), manifest.ToJson(), new UTF8Encoding(false));
            return manifest;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static UpdatePackageRef Ref(string path, string baseUrl, string? fingerprint) => new()
    {
        Url = baseUrl + Path.GetFileName(path),
        Sha256 = Sha256(path),
        Size = new FileInfo(path).Length,
        Fingerprint = fingerprint
    };

    private static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>合并各平台的 update.json（<c>&lt;目录&gt;/&lt;rid&gt;/update.json</c>，只取版本相同的）为一个。</summary>
    public static UpdateManifest Merge(string updatesDir, string version, string outputFile)
    {
        version = version.Trim().TrimStart('v', 'V');
        var merged = new UpdateManifest { Version = version };
        foreach (string dir in Directory.GetDirectories(updatesDir).OrderBy(d => d, StringComparer.Ordinal))
        {
            string file = Path.Combine(dir, UpdatePackages.UpdateManifestFileName);
            if (!File.Exists(file)) continue;
            var part = UpdateManifest.Parse(File.ReadAllText(file));
            if (!string.Equals(part.Version, version, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var (rid, packages) in part.Rids) merged.Rids[rid] = packages;
        }
        if (merged.Rids.Count == 0) throw new InvalidDataException($"{updatesDir} 下没有 v{version} 的 update.json。");
        File.WriteAllText(outputFile, merged.ToJson(), new UTF8Encoding(false));
        return merged;
    }

    /// <summary>
    /// 与上一版的 update.json 比较：runtime / core 指纹相同的改为引用上一版的地址（及其 SHA256 / 大小），不再上传。
    /// 改写 <paramref name="manifestFile"/>，返回需要上传的附件文件名（含 update.json）。
    /// </summary>
    public static List<string> ReuseFromPrevious(string manifestFile, string? previousFile)
    {
        var current = UpdateManifest.Parse(File.ReadAllText(manifestFile));
        UpdateManifest? previous = null;
        if (previousFile is not null && File.Exists(previousFile))
        {
            try { previous = UpdateManifest.Parse(File.ReadAllText(previousFile)); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException) { previous = null; }
        }

        var upload = new List<string>();
        foreach (var (rid, packages) in current.Rids)
        {
            upload.Add(FileName(packages.App!.Url));
            UpdateRidPackages? old = null;
            previous?.Rids.TryGetValue(rid, out old);
            packages.Runtime = Reuse(packages.Runtime!, old?.Runtime, upload);
            packages.Core = Reuse(packages.Core!, old?.Core, upload);
        }
        upload.Add(UpdatePackages.UpdateManifestFileName);
        File.WriteAllText(manifestFile, current.ToJson(), new UTF8Encoding(false));
        return upload;
    }

    private static UpdatePackageRef Reuse(UpdatePackageRef current, UpdatePackageRef? old, List<string> upload)
    {
        if (old is not null && !string.IsNullOrWhiteSpace(old.Fingerprint) && !string.IsNullOrWhiteSpace(old.Url) &&
            string.Equals(old.Fingerprint, current.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return old;
        }
        upload.Add(FileName(current.Url));
        return current;
    }

    private static string FileName(string url) => url[(url.LastIndexOf('/') + 1)..];
}
