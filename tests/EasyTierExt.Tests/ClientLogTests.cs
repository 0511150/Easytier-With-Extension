using System.Net;
using EasyTierExt.HostCore.Diagnostics;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>报错只通知一行精简版（完整内容在日志里）。</summary>
public class ClientLogTests
{
    [Fact]
    public void Brief_TakesFirstLine_AndTruncates()
    {
        Assert.Equal("网络“mc”的核心进程意外退出（代码 1），连接已断开", ClientLog.Brief("网络“mc”的核心进程意外退出（代码 1），连接已断开。\n\n最近的日志：\nxxx"));
        Assert.Equal(new string('a', 60) + "…", ClientLog.Brief(new string('a', 80)));
        Assert.Equal("", ClientLog.Brief((string?)null));
    }

    [Fact]
    public void Brief_SimplifiesCommonNetworkErrors()
    {
        Assert.Equal("文件不存在（404）", ClientLog.Brief(new HttpRequestException("Response status code does not indicate success: 404 (Not Found).", null, HttpStatusCode.NotFound)));
        Assert.Equal("连接超时", ClientLog.Brief(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.")));
        Assert.Equal("服务器返回 502", ClientLog.Brief(new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway)));
    }

    [Fact]
    public void Write_AppendsToLogFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_log_{Guid.NewGuid():N}");
        ClientLog.Init(dir);
        ClientLog.Write("安装 测试 失败：System.Exception: boom");
        Assert.Contains("boom", File.ReadAllText(Path.Combine(dir, "logs", "client.log")));
    }
}
