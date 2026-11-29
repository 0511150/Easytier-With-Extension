using System.Diagnostics;
using System.Text;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>启动 bash / pwsh 子进程的打包脚本测试：单独运行，不与屏幕共享等对时间敏感的测试并行抢占 CPU。</summary>
[CollectionDefinition(nameof(PackagingScriptCollection), DisableParallelization = true)]
public sealed class PackagingScriptCollection
{
}

/// <summary>
/// Linux 安装包里的 install.sh / uninstall.sh：用 bash 实际执行（Windows 上用 Git Bash；没有 bash 时跳过），
/// 系统命令（ldconfig、id、getent）由测试目录里的假程序代替。
/// </summary>
[Collection(nameof(PackagingScriptCollection))]
public sealed class LinuxPackagingScriptTests : IDisposable
{
    private const string AppId = "easytier-with-extension";
    private static readonly string LinuxPackagingDir = Path.Combine(SecurityHardeningTests.FindRepoRoot(), "packaging", "linux");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"etpkgsh-{Guid.NewGuid():N}");

    public LinuxPackagingScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void LinuxPackagingFiles_UseLfLineEndings()
    {
        foreach (var name in new[] { "install.sh", "uninstall.sh", AppId + ".desktop" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(LinuxPackagingDir, name));
            Assert.True(Array.IndexOf(bytes, (byte)'\r') < 0, $"{name} 含 CR：在 Linux 上执行或解析的文件必须是 LF 换行");
        }
    }

    [Fact]
    public void GitAttributes_ForceLfForShellScriptsAndDesktopFiles()
    {
        // GitHub 的 windows-latest 默认 core.autocrlf=true：没有这些规则时检出的脚本是 CRLF，发布流程的测试失败、Linux 上无法执行
        var root = SecurityHardeningTests.FindRepoRoot();
        foreach (var attributes in new[] { Path.Combine(root, ".gitattributes"), Path.Combine(root, "registry", ".gitattributes") })
        {
            Assert.True(File.Exists(attributes), $"缺少 {attributes}");
            var rules = File.ReadAllLines(attributes)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                .ToList();
            Assert.Contains(rules, r => r[0] == "*.sh" && r.Contains("eol=lf"));
        }
        var rootRules = File.ReadAllText(Path.Combine(root, ".gitattributes"));
        Assert.Matches(@"(?m)^\*\.desktop\s+.*eol=lf", rootRules);
    }

    [Fact]
    public void InstallScript_DetectsLibicu_WhenLdconfigCacheIsLarge()
    {
        // ldconfig -p | grep -q 在 pipefail 下：grep 匹配后退出，ldconfig 收到 SIGPIPE，装了 libicu 也会误报“未检测到”
        var bash = SecurityHardeningTests.FindBash();
        if (bash is null)
        {
            return; // 没有 bash（例如未装 Git 的 Windows）时跳过
        }
        var pkg = MakeInstallPackage();
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var withIcu = MakeFakeBin("bin-icu", ("ldconfig", """
            #!/bin/sh
            echo "	libicuuc.so.74 (libc6,x86-64) => /lib/x86_64-linux-gnu/libicuuc.so.74"
            i=0
            while [ $i -lt 6000 ]; do
              echo "	libfoo$i.so.1 (libc6,x86-64) => /lib/x86_64-linux-gnu/libfoo$i.so.1"
              i=$((i+1))
            done
            """));

        var (exit, output) = RunScript(bash, Path.Combine(pkg, "install.sh"),
            ["--no-setcap", "--prefix", SecurityHardeningTests.ToBashPath(Path.Combine(_root, "inst-icu"))],
            new() { ["HOME"] = SecurityHardeningTests.ToBashPath(home), ["XDG_DATA_HOME"] = SecurityHardeningTests.ToBashPath(Path.Combine(home, "share")) },
            withIcu);
        Assert.True(exit == 0, output);
        Assert.DoesNotContain("未检测到 libicu", output);

        if (OperatingSystem.IsWindows())
        {
            // Git Bash 上没有真正的 libicuuc.so：缓存里也没有时应当提示（Linux 主机可能装了 libicu，不检查）
            var withoutIcu = MakeFakeBin("bin-noicu", ("ldconfig", """
                #!/bin/sh
                i=0
                while [ $i -lt 6000 ]; do echo "	libfoo$i.so.1 => /lib/libfoo$i.so.1"; i=$((i+1)); done
                """));
            (exit, output) = RunScript(bash, Path.Combine(pkg, "install.sh"),
                ["--no-setcap", "--prefix", SecurityHardeningTests.ToBashPath(Path.Combine(_root, "inst-noicu"))],
                new() { ["HOME"] = SecurityHardeningTests.ToBashPath(home), ["XDG_DATA_HOME"] = SecurityHardeningTests.ToBashPath(Path.Combine(home, "share")) },
                withoutIcu);
            Assert.True(exit == 0, output);
            Assert.Contains("未检测到 libicu", output);
        }
    }

    [Fact]
    public void UninstallScript_UserMode_RemovesAutostartAndPurgesData()
    {
        var bash = SecurityHardeningTests.FindBash();
        if (bash is null)
        {
            return;
        }
        var home = Path.Combine(_root, "user");
        var install = MakeInstalledApp(Path.Combine(_root, "user-app"));
        var autostart = WriteAutostart(home, "/somewhere/else/EasyTierClient");
        var data = WriteUserData(home);

        var (exit, output) = RunScript(bash, Path.Combine(LinuxPackagingDir, "uninstall.sh"),
            ["--purge", "--prefix", SecurityHardeningTests.ToBashPath(install)],
            new() { ["HOME"] = SecurityHardeningTests.ToBashPath(home), ["XDG_DATA_HOME"] = SecurityHardeningTests.ToBashPath(Path.Combine(home, "share")) });
        Assert.True(exit == 0, output);
        Assert.False(Directory.Exists(install));
        Assert.False(File.Exists(autostart)); // 当前用户卸载：自启项一律删除
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public void UninstallScript_System_CleansSudoUsersAutostartAndData_NotRootsHome()
    {
        // --system 模式会处理 /usr/share/applications 等系统路径（不存在的文件，rm -f 无副作用）：只在 Windows 的 Git Bash 上执行，
        // 不在真实的 Linux 主机上以假 root 身份运行
        var bash = SecurityHardeningTests.FindBash();
        if (bash is null || !OperatingSystem.IsWindows())
        {
            return;
        }
        var alice = Path.Combine(_root, "alice");
        var rootHome = Directory.CreateDirectory(Path.Combine(_root, "roothome")).FullName;
        var fakeBin = MakeFakeBin("bin-sudo",
            ("id", "#!/bin/sh\necho 0\n"),
            ("getent", $"#!/bin/sh\n[ \"$1\" = passwd ] && [ \"$2\" = alice ] && {{ echo 'alice:x:1000:1000::{SecurityHardeningTests.ToBashPath(alice)}:/bin/bash'; exit 0; }}\nexit 2\n"));
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = SecurityHardeningTests.ToBashPath(rootHome),
            ["SUDO_USER"] = "alice",
            ["XDG_CONFIG_HOME"] = null,
        };

        // 1) 自启项指向本次卸载的系统安装：删除；--purge 删除的是 alice 的数据（末尾带 / 的 --prefix 也能匹配）
        var install = MakeInstalledApp(Path.Combine(_root, "opt", "app"));
        var installBash = SecurityHardeningTests.ToBashPath(install);
        var autostart = WriteAutostart(alice, installBash + "/EasyTierClient");
        var data = WriteUserData(alice);
        var (exit, output) = RunScript(bash, Path.Combine(LinuxPackagingDir, "uninstall.sh"),
            ["--system", "--purge", "--prefix", installBash + "/"], env, fakeBin);
        Assert.True(exit == 0, output);
        Assert.False(Directory.Exists(install));
        Assert.False(File.Exists(autostart), output);
        Assert.False(Directory.Exists(data), output);
        Assert.Empty(Directory.GetFileSystemEntries(rootHome));

        // 2) alice 的自启项指向她自己的当前用户安装：保留；不带 --purge 时数据也保留
        install = MakeInstalledApp(Path.Combine(_root, "opt", "app"));
        autostart = WriteAutostart(alice, SecurityHardeningTests.ToBashPath(alice) + "/.local/opt/" + AppId + "/EasyTierClient");
        data = WriteUserData(alice);
        (exit, output) = RunScript(bash, Path.Combine(LinuxPackagingDir, "uninstall.sh"),
            ["--system", "--prefix", installBash], env, fakeBin);
        Assert.True(exit == 0, output);
        Assert.False(Directory.Exists(install));
        Assert.True(File.Exists(autostart), output);
        Assert.True(Directory.Exists(data));
    }

    // ---------------- 辅助 ----------------

    private string MakeInstallPackage()
    {
        var pkg = Path.Combine(_root, "pkg");
        Directory.CreateDirectory(Path.Combine(pkg, "core"));
        File.Copy(Path.Combine(LinuxPackagingDir, "install.sh"), Path.Combine(pkg, "install.sh"));
        File.Copy(Path.Combine(LinuxPackagingDir, AppId + ".desktop"), Path.Combine(pkg, AppId + ".desktop"));
        File.WriteAllText(Path.Combine(pkg, "EasyTierClient"), "client");
        File.WriteAllText(Path.Combine(pkg, "core", "easytier-core"), "core");
        return pkg;
    }

    private static string MakeInstalledApp(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "core"));
        File.WriteAllText(Path.Combine(dir, "EasyTierClient"), "client");
        File.WriteAllText(Path.Combine(dir, "core", "easytier-core"), "core");
        return dir;
    }

    private static string WriteAutostart(string home, string exePath)
    {
        var dir = Directory.CreateDirectory(Path.Combine(home, ".config", "autostart")).FullName;
        var path = Path.Combine(dir, AppId + ".desktop");
        File.WriteAllText(path, $"[Desktop Entry]\nType=Application\nExec=\"{exePath}\" --autostart\nTerminal=false\n");
        return path;
    }

    private static string WriteUserData(string home)
    {
        var dir = Directory.CreateDirectory(Path.Combine(home, ".config", "Easytier_With_Extension")).FullName;
        File.WriteAllText(Path.Combine(dir, "client.json"), "{}");
        return dir;
    }

    /// <summary>在 <c>_root/name</c> 下写入假命令（LF 换行、可执行），返回目录。</summary>
    private string MakeFakeBin(string name, params (string File, string Script)[] commands)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        foreach (var (file, script) in commands)
        {
            var path = Path.Combine(dir, file);
            File.WriteAllText(path, script.ReplaceLineEndings("\n").TrimEnd('\n') + "\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        return dir;
    }

    private static (int ExitCode, string Output) RunScript(
        string bash, string script, string[] args, Dictionary<string, string?> env, string? prependPath = null)
    {
        var psi = new ProcessStartInfo(bash)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            // 脚本输出 UTF-8 中文；不指定时 Windows 按控制台代码页解码，断言会误判
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (prependPath is not null)
        {
            // Git for Windows 的 bin\bash.exe 启动器会把 /usr/bin 等放回 PATH 最前面，从外面加的假命令（如 id）就失效了：
            // 改为在 bash 里面把假命令目录放到 PATH 最前，再执行脚本
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("PATH=\"$ET_FAKE_BIN:$PATH\"; export PATH; exec bash \"$@\"");
            psi.ArgumentList.Add("bash");
            psi.Environment["ET_FAKE_BIN"] = SecurityHardeningTests.ToBashPath(prependPath);
        }
        psi.ArgumentList.Add(SecurityHardeningTests.ToBashPath(script));
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        foreach (var (key, value) in env)
        {
            if (value is null)
            {
                psi.Environment.Remove(key);
            }
            else
            {
                psi.Environment[key] = value;
            }
        }
        using var proc = Process.Start(psi)!;
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(60_000));
        return (proc.ExitCode, stdout.Result + stderr.Result);
    }
}
