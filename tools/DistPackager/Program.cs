namespace DistPackager;

public static class Program
{
    private const string Usage =
        """
        DistPackager：EasyTier with Extension 分发包工具

        用法：
          DistPackager tar    --input <目录> --output <文件.tar.gz> [--root <包内根目录名>]
          DistPackager zip    --input <目录> --output <文件.zip>    [--root <包内根目录名>]
          DistPackager macapp --input <目录> --output <父目录> --version <版本号> [--icon <文件.icns>] [--name <应用名>]
          DistPackager verify-arch --input <目录> --arch <x64|arm64>
          DistPackager install-manifest --input <程序目录> --rid <rid> --version <版本号>
          DistPackager update-parts --input <目录> --rid <rid> --version <版本号> --output <目录> [--base <程序目录相对路径>] [--root <包内根目录名>] [--base-url <地址前缀>]
          DistPackager update-merge --input <dist/updates> --version <版本号> --output <update.json>
          DistPackager update-reuse --manifest <update.json> [--previous <上一版 update.json>] --upload-list <文件>
          DistPackager update-split --package <完整客户端包> --rid <rid> --version <版本号> --output <目录> [--base-url <地址前缀>]
          DistPackager win-launcher --input <程序目录> --output <EasyTier.exe>

        权限规则：ELF / Mach-O 可执行文件、*.sh、无扩展名的 EasyTierClient / easytier-core / easytier-cli 为 0755，
        其余文件 0644，目录 0755。zip 把权限写入 ExternalAttributes 高 16 位。
        换行：*.sh、*.command、*.desktop 写入包内时把 CRLF 换成 LF。
        verify-arch：递归检查目录中所有 .exe / .dll / .sys 的 PE Machine 字段（x64 为 0x8664，arm64 为 0xAA64），
        纯 IL 的 AnyCPU 托管程序集跳过；有不匹配或不是 PE 的文件时列出并以退出码 1 失败。
        """;

    public static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        string command = args[0].ToLowerInvariant();
        var options = ParseOptions(args.AsSpan(1));
        string Require(string key) => options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException($"缺少参数 --{key}。");
        options.TryGetValue("root", out string? root);

        switch (command)
        {
            case "tar":
                TarPackager.Create(Require("input"), Require("output"), root);
                Console.WriteLine("已生成 " + Path.GetFullPath(options["output"]));
                return 0;
            case "zip":
                ZipPackager.Create(Require("input"), Require("output"), root);
                Console.WriteLine("已生成 " + Path.GetFullPath(options["output"]));
                return 0;
            case "macapp":
                options.TryGetValue("icon", out string? icon);
                options.TryGetValue("name", out string? name);
                string app = MacAppAssembler.Assemble(
                    Require("input"), Require("output"), Require("version"), icon,
                    string.IsNullOrWhiteSpace(name) ? MacAppAssembler.DefaultAppName : name);
                Console.WriteLine("已生成 " + app);
                return 0;
            case "verify-arch":
                return VerifyArch(Require("input"), Require("arch"));
            case "install-manifest":
            {
                var m = UpdatePartsBuilder.WriteInstallManifest(Require("input"), Require("rid"), Require("version"));
                Console.WriteLine($"已写入 install-manifest.json（runtime {m.Runtime.Fingerprint[..12]}，{m.Runtime.Files.Count} 个文件；core {m.Core.Fingerprint[..12]}，{m.Core.Files.Count} 个文件）");
                return 0;
            }
            case "update-parts":
            {
                options.TryGetValue("base", out string? baseSubdir);
                options.TryGetValue("base-url", out string? baseUrl);
                var m = UpdatePartsBuilder.Build(Require("input"), baseSubdir ?? string.Empty, Require("rid"), Require("version"),
                    Require("output"), root, string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl);
                foreach (var (rid, p) in m.Rids)
                {
                    Console.WriteLine($"{rid}：app {p.App!.Size / 1048576.0:N1} MB，runtime {p.Runtime!.Size / 1048576.0:N1} MB（{p.Runtime.Fingerprint![..12]}），core {p.Core!.Size / 1048576.0:N1} MB（{p.Core.Fingerprint![..12]}）");
                }
                return 0;
            }
            case "update-merge":
            {
                var m = UpdatePartsBuilder.Merge(Require("input"), Require("version"), Require("output"));
                Console.WriteLine($"已合并 {m.Rids.Count} 个平台：{string.Join(", ", m.Rids.Keys)}");
                return 0;
            }
            case "update-split":
            {
                options.TryGetValue("base-url", out string? baseUrl);
                var m = UpdateSplitter.Split(Require("package"), Require("rid"), Require("version"), Require("output"),
                    string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl);
                var p = m.Rids[options["rid"]];
                Console.WriteLine($"{options["rid"]}：app {p.App!.Size / 1048576.0:N1} MB，runtime {p.Runtime!.Size / 1048576.0:N1} MB（{p.Runtime.Fingerprint![..12]}），core {p.Core!.Size / 1048576.0:N1} MB（{p.Core.Fingerprint![..12]}）");
                return 0;
            }
            case "win-launcher":
                WindowsLauncher.Create(Require("input"), Require("output"));
                Console.WriteLine("已生成 " + Path.GetFullPath(options["output"]));
                return 0;
            case "update-reuse":
            {
                options.TryGetValue("previous", out string? previous);
                var upload = UpdatePartsBuilder.ReuseFromPrevious(Require("manifest"), string.IsNullOrWhiteSpace(previous) ? null : previous);
                File.WriteAllLines(Require("upload-list"), upload);
                Console.WriteLine($"需要上传 {upload.Count} 个附件：{string.Join(", ", upload)}");
                return 0;
            }
            default:
                Console.Error.WriteLine("未知子命令：" + args[0]);
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }

    private static int VerifyArch(string input, string arch)
    {
        var result = PeArchitecture.Verify(input, arch);
        string root = Path.GetFullPath(input);
        if (result.Success)
        {
            Console.WriteLine($"架构检查通过（{result.Arch}）：{root}，共 {result.CheckedFiles} 个 PE 文件，其中 {result.SkippedIlOnly} 个纯 IL 程序集跳过。");
            return 0;
        }
        Console.Error.WriteLine($"架构检查失败：{root} 中有 {result.Mismatches.Count} 个文件不是 {result.Arch}：");
        foreach (var m in result.Mismatches)
        {
            Console.Error.WriteLine($"  {m.RelativePath}（{m.Actual}）");
        }
        return 1;
    }

    internal static Dictionary<string, string> ParseOptions(ReadOnlySpan<string> args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"无法识别的参数：{a}");
            }
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"参数 {a} 缺少取值。");
            }
            map[a[2..]] = args[++i];
        }
        return map;
    }
}
