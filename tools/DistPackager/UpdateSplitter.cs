using EasyTierExt.Contracts.Update;

namespace DistPackager;

/// <summary>
/// 从已发布的完整客户端包（主仓库 Release 附件）拆出增量更新包：解压后按包内布局定位程序目录，再交给 <see cref="UpdatePartsBuilder.Build"/>。
/// 更新仓库的工作流用它生成 app / runtime / core 包，不需要对更新仓库以外的写权限，拆出的各文件与完整包内的文件相同。
/// </summary>
public static class UpdateSplitter
{
    public const string MacAppName = "EasyTier with Extension";

    public static UpdateManifest Split(string packagePath, string rid, string version, string outputDir, string? baseUrl)
    {
        string work = Path.Combine(Path.GetTempPath(), "et_update_split_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            Extract(packagePath, work);

            string input = work;
            string baseSubdir = string.Empty;
            string? root = null;
            if (rid.StartsWith("osx-", StringComparison.OrdinalIgnoreCase))
            {
                var apps = Directory.GetDirectories(work, "*.app");
                if (apps.Length != 1) throw new InvalidDataException($"{Path.GetFileName(packagePath)} 中应有且只有一个 .app。");
                baseSubdir = Path.GetFileName(apps[0]) + "/Contents/MacOS";
            }
            else if (rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.Combine(work, "EasyTierClient.exe")) && Directory.GetDirectories(work) is [var only] && File.Exists(Path.Combine(only, "EasyTierClient.exe")))
            {
                // Windows 3.0.2 起：根目录是启动器 EasyTier.exe 与程序目录 app。增量包只按程序目录打包（不含启动器），与之前的包布局一致
                input = only;
            }
            else if (rid.StartsWith("linux-", StringComparison.OrdinalIgnoreCase))
            {
                var dirs = Directory.GetDirectories(work);
                if (dirs.Length != 1 || Directory.GetFiles(work).Length != 0)
                {
                    throw new InvalidDataException($"{Path.GetFileName(packagePath)} 应只含一个根目录。");
                }
                root = Path.GetFileName(dirs[0]);
                input = dirs[0];
            }

            // 包内 install-manifest.json 的指纹必须与拆出来的一致，否则客户端的本机指纹对不上
            string baseDir = baseSubdir.Length == 0 ? input : Path.Combine(input, baseSubdir);
            var install = InstallManifest.TryRead(baseDir)
                ?? throw new InvalidDataException($"{Path.GetFileName(packagePath)} 中没有 install-manifest.json（3.0.0 之前的包不支持增量更新）。");
            if (!string.Equals(install.Rid, rid, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"install-manifest.json 的平台 {install.Rid} 与 {rid} 不符。");
            }

            var manifest = UpdatePartsBuilder.Build(input, baseSubdir, rid, version, outputDir, root, baseUrl);
            var p = manifest.Rids[rid];
            if (!string.Equals(p.Runtime!.Fingerprint, install.Runtime.Fingerprint, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(p.Core!.Fingerprint, install.Core.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("拆出的 runtime / core 指纹与包内 install-manifest.json 不一致。");
            }
            return manifest;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static void Extract(string packagePath, string destination)
    {
        if (packagePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || packagePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(packagePath);
            using var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress);
            System.Formats.Tar.TarFile.ExtractToDirectory(gz, destination, overwriteFiles: true);
        }
        else
        {
            System.IO.Compression.ZipFile.ExtractToDirectory(packagePath, destination);
        }
    }
}
