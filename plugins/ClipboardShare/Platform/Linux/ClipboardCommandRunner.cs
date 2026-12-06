using System.Diagnostics;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Linux;

/// <summary>命令运行结果。</summary>
/// <param name="ExitCode">退出码（超时或输出过大被结束时为 -1）。</param>
/// <param name="Output">标准输出（写入类命令为空）。</param>
/// <param name="Error">标准错误（已去掉首尾空白）。</param>
public sealed record CommandResult(int ExitCode, byte[] Output, string Error)
{
    /// <summary>超时未结束，已被结束。</summary>
    public bool TimedOut { get; init; }

    /// <summary>输出超过上限，已被结束（<see cref="Output"/> 为空）。</summary>
    public bool OutputTooLarge { get; init; }

    public bool Success => ExitCode == 0 && !TimedOut && !OutputTooLarge;

    /// <summary>失败原因（中文，用于界面提示）。</summary>
    public string Describe(string tool)
    {
        if (TimedOut) return Tr($"{tool} 未响应", $"{tool} isn't responding");
        if (OutputTooLarge) return Tr($"{tool} 输出的内容过大", $"{tool} output is too large");
        return string.IsNullOrWhiteSpace(Error) ? Tr($"{tool} 退出码 {ExitCode}", $"{tool} exit code {ExitCode}") : Tr($"{tool}：{FirstLine(Error)}", $"{tool}: {FirstLine(Error)}");
    }

    private static string FirstLine(string text)
    {
        int nl = text.IndexOfAny(['\r', '\n']);
        return nl >= 0 ? text[..nl] : text;
    }
}

/// <summary>运行剪贴板命令行工具（可替换为假实现做单元测试）。所有方法在剪贴板工作线程上调用。</summary>
public interface IClipboardCommandRunner
{
    /// <summary>运行命令并读取标准输出（最多 <paramref name="maxOutputBytes"/> 字节）。程序无法启动时抛出异常。</summary>
    CommandResult Run(ClipboardCommand command, int timeoutMs, int maxOutputBytes);

    /// <summary>
    /// 把 <paramref name="input"/> 写入标准输入后等待命令退出。wl-copy / xclip / xsel 写入后会 fork 到后台继续提供内容，
    /// 这里只等待前台进程退出，不等待后台进程。程序无法启动时抛出异常。
    /// </summary>
    CommandResult RunWithInput(ClipboardCommand command, byte[] input, int timeoutMs);

    /// <summary>启动常驻命令（wl-paste --watch）：每输出一行调用 <paramref name="onLine"/>，退出时调用 <paramref name="onExited"/>。程序无法启动时抛出异常。</summary>
    IClipboardWatch StartWatch(ClipboardCommand command, Action onLine, Action onExited);
}

/// <summary>常驻命令。Dispose 时结束它（及其子进程）。</summary>
public interface IClipboardWatch : IDisposable
{
    bool HasExited { get; }

    /// <summary>已退出时的标准错误内容。</summary>
    string ErrorText { get; }
}

/// <summary>用 <see cref="Process"/> 运行命令的实现。</summary>
public sealed class ProcessCommandRunner : IClipboardCommandRunner
{
    public static ProcessCommandRunner Instance { get; } = new();

    public CommandResult Run(ClipboardCommand command, int timeoutMs, int maxOutputBytes)
    {
        ArgumentNullException.ThrowIfNull(command);
        var process = Start(command);
        try
        {
            CloseQuietly(process.StandardInput);
            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = Task.Run(() => ReadLimited(process.StandardOutput.BaseStream, maxOutputBytes));
            Observe(errorTask);
            Observe(outputTask);

            var watch = Stopwatch.StartNew();
            if (!outputTask.Wait(Math.Max(0, timeoutMs)))
            {
                Kill(process);
                return new CommandResult(-1, [], string.Empty) { TimedOut = true };
            }
            var (output, tooLarge) = outputTask.Result;
            if (tooLarge)
            {
                Kill(process);
                return new CommandResult(-1, [], string.Empty) { OutputTooLarge = true };
            }
            int remaining = (int)Math.Max(100, timeoutMs - watch.ElapsedMilliseconds);
            if (!process.WaitForExit(remaining))
            {
                Kill(process);
                return new CommandResult(-1, output, string.Empty) { TimedOut = true };
            }
            string error = errorTask.Wait(500) ? errorTask.Result.Trim() : string.Empty;
            return new CommandResult(process.ExitCode, output, error);
        }
        finally
        {
            process.Dispose();
        }
    }

    public CommandResult RunWithInput(ClipboardCommand command, byte[] input, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(input);
        var process = Start(command);
        // 后台进程会继承输出管道并一直持有到它退出（内容被其他程序替换时），只在后台读取，不等待读完；读完后再释放 Process
        var errorTask = process.StandardError.ReadToEndAsync();
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        Observe(errorTask);
        Observe(outputTask);

        var writer = Task.Run(() =>
        {
            try
            {
                var stdin = process.StandardInput.BaseStream;
                stdin.Write(input);
                stdin.Flush();
            }
            catch (IOException)
            {
                // 命令提前退出（如无法连接显示）：按退出码报告
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                CloseQuietly(process.StandardInput);
            }
        });
        Observe(writer);

        CommandResult result;
        if (!process.WaitForExit(Math.Max(0, timeoutMs)))
        {
            Kill(process);
            result = new CommandResult(-1, [], string.Empty) { TimedOut = true };
        }
        else
        {
            int exitCode = process.ExitCode;
            string error = exitCode != 0 && errorTask.Wait(500) ? errorTask.Result.Trim() : string.Empty;
            result = new CommandResult(exitCode, [], error);
        }
        Task.WhenAll(errorTask, outputTask, writer).ContinueWith(_ => process.Dispose(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        return result;
    }

    public IClipboardWatch StartWatch(ClipboardCommand command, Action onLine, Action onExited)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(onLine);
        ArgumentNullException.ThrowIfNull(onExited);
        var process = new Process { StartInfo = CreateStartInfo(command), EnableRaisingEvents = true };
        var watch = new ProcessWatch(process);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null && !watch.Disposed) onLine();
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) watch.AppendError(e.Data);
        };
        process.Exited += (_, _) =>
        {
            if (!watch.Disposed) onExited();
        };
        if (!process.Start()) throw new InvalidOperationException(Tr($"无法启动 {command.FileName}", $"Can't start {command.FileName}"));
        CloseQuietly(process.StandardInput);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return watch;
    }

    private static Process Start(ClipboardCommand command) =>
        Process.Start(CreateStartInfo(command)) ?? throw new InvalidOperationException(Tr($"无法启动 {command.FileName}", $"Can't start {command.FileName}"));

    private static ProcessStartInfo CreateStartInfo(ClipboardCommand command)
    {
        var psi = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in command.Arguments) psi.ArgumentList.Add(arg);
        return psi;
    }

    /// <summary>读取到结尾；超过上限时停止并返回 tooLarge。</summary>
    private static (byte[] Data, bool TooLarge) ReadLimited(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > maxBytes) return ([], true);
            buffer.Write(chunk, 0, read);
        }
        return (buffer.ToArray(), false);
    }

    private static void CloseQuietly(StreamWriter writer)
    {
        try { writer.Close(); } catch { }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    /// <summary>避免未观察的任务异常（进程被结束后读取失败属于正常情况）。</summary>
    private static void Observe(Task task) =>
        task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private sealed class ProcessWatch(Process process) : IClipboardWatch
    {
        private readonly StringBuilder _error = new();
        private int _disposed;

        public bool Disposed => Volatile.Read(ref _disposed) != 0;

        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch { return true; }
            }
        }

        public string ErrorText
        {
            get
            {
                if (HasExited)
                {
                    // 等待标准错误读完（进程已退出，很快结束）
                    try { Task.Run(() => process.WaitForExit()).Wait(500); } catch { }
                }
                lock (_error) return _error.ToString().Trim();
            }
        }

        public void AppendError(string line)
        {
            lock (_error)
            {
                if (_error.Length < 4096) _error.AppendLine(line);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Kill(process);
            try { process.Dispose(); } catch { }
        }
    }
}
