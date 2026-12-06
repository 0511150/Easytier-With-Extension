using System.Diagnostics;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Unix;

/// <summary>一次性运行的结果。</summary>
public sealed record FfmpegRunResult(int ExitCode, byte[] StandardOutput, string StandardError, bool TimedOut);

/// <summary>
/// ffmpeg（或任意命令行工具）子进程封装：参数用 <see cref="ProcessStartInfo.ArgumentList"/> 逐个传递（不经 shell，不需要转义），
/// 标准错误在后台收集最后若干行（用于失败提示），标准输入 / 输出按需重定向为二进制流；结束时连同子进程树一起终止。
/// </summary>
public sealed class FfmpegProcess : IDisposable
{
    private const int MaxStderrLines = 40;

    private readonly Process _process;
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderr = new();
    private readonly TaskCompletionSource _stderrClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private FfmpegProcess(Process process, string fileName, IReadOnlyList<string> arguments)
    {
        _process = process;
        FileName = fileName;
        Arguments = arguments;
    }

    public string FileName { get; }

    public IReadOnlyList<string> Arguments { get; }

    public int Id { get; private set; }

    /// <summary>
    /// 启动进程。<paramref name="redirectInput"/> / <paramref name="redirectOutput"/> 决定是否接管标准输入 / 输出（不接管的流继承为空设备）。
    /// 文件不存在或无法执行时抛出异常（<see cref="System.ComponentModel.Win32Exception"/> 等），由调用方处理。
    /// </summary>
    public static FfmpegProcess Start(string fileName, IReadOnlyList<string> arguments, bool redirectInput, bool redirectOutput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (redirectInput)
        {
            // 不写 BOM：标准输入只用于二进制数据
            psi.StandardInputEncoding = new UTF8Encoding(false);
        }
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var wrapper = new FfmpegProcess(process, fileName, [.. arguments]);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                wrapper._stderrClosed.TrySetResult();
                return;
            }
            wrapper.AppendStderr(e.Data);
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(Tr($"无法启动进程：{fileName}", $"Can't start the process: {fileName}"));
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        wrapper.Id = process.Id;
        process.BeginErrorReadLine();
        return wrapper;
    }

    /// <summary>标准输入（需 redirectInput）。写入后调用 Flush；结束输入用 <see cref="CloseInput"/>。</summary>
    public Stream StandardInput => _process.StandardInput.BaseStream;

    /// <summary>标准输出（需 redirectOutput），二进制读取。</summary>
    public Stream StandardOutput => _process.StandardOutput.BaseStream;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>退出码；仍在运行或无法获取时为 null。</summary>
    public int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>标准错误的最后若干行（换行分隔）。</summary>
    public string StandardErrorTail
    {
        get
        {
            lock (_stderrLock)
            {
                return string.Join('\n', _stderr);
            }
        }
    }

    /// <summary>标准错误最后一条非空行（用于界面提示），没有输出时为 null。</summary>
    public string? LastErrorLine
    {
        get
        {
            lock (_stderrLock)
            {
                return _stderr.LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
            }
        }
    }

    public async Task WaitForExitAsync(CancellationToken ct = default)
    {
        await _process.WaitForExitAsync(ct).ConfigureAwait(false);
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        try
        {
            return _process.WaitForExit(timeout);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>关闭标准输入（告诉 ffmpeg 输入结束，它会处理完剩余数据后退出）。</summary>
    public void CloseInput()
    {
        try
        {
            if (_process.StartInfo.RedirectStandardInput)
            {
                _process.StandardInput.Close();
            }
        }
        catch
        {
        }
    }

    /// <summary>立即结束进程及其子进程（已退出时无操作）。</summary>
    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private void AppendStderr(string line)
    {
        lock (_stderrLock)
        {
            _stderr.Enqueue(line);
            while (_stderr.Count > MaxStderrLines)
            {
                _stderr.Dequeue();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        CloseInput();
        Kill();
        WaitForExit(TimeSpan.FromSeconds(2));
        try
        {
            _process.Dispose();
        }
        catch
        {
        }
    }

    /// <summary>
    /// 运行到结束并收集全部标准输出（上限 <paramref name="maxOutputBytes"/>，超出部分丢弃）与标准错误。
    /// 超时或取消时结束进程并返回 <see cref="FfmpegRunResult.TimedOut"/> = true；无法启动时返回退出码 -1。
    /// </summary>
    public static async Task<FfmpegRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default,
        int maxOutputBytes = 64 * 1024 * 1024)
    {
        FfmpegProcess process;
        try
        {
            process = Start(fileName, arguments, redirectInput: false, redirectOutput: true);
        }
        catch (Exception ex)
        {
            return new FfmpegRunResult(-1, [], ex.Message, false);
        }

        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var output = new MemoryStream();
            bool timedOut = false;
            try
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    int read = await process.StandardOutput.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    int keep = (int)Math.Min(read, Math.Max(0, maxOutputBytes - output.Length));
                    if (keep > 0) output.Write(buffer, 0, keep);
                }
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                // 等标准错误读完（进程退出后很快结束）
                await Task.WhenAny(process._stderrClosed.Task, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                process.Kill();
            }
            catch
            {
                process.Kill();
            }

            return new FfmpegRunResult(process.ExitCode ?? -1, output.ToArray(), process.StandardErrorTail, timedOut);
        }
    }
}
