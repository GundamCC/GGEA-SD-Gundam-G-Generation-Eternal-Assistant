using System.Diagnostics;
using System.IO;
using GGEA.App.Device;

namespace GGEA.Tests;

/// <summary>用真实长运行子进程验证取消、超时和输出管道回收，不依赖 FakeAdb。</summary>
public sealed class AdbProcessLifetimeTests
{
    private const string AdbPath = @"C:\Emulator\adb.exe";
    private const string ServerStartFailure = """
        * daemon not running; starting now at tcp:5037
        could not read ok from ADB Server
        * failed to start daemon
        adb.exe: failed to check server version: cannot connect to daemon
        """;

    /// <summary>仅允许已选客户端在默认端口启动失败时重试只读枚举，不能重放设备操作或覆盖指定端口。</summary>
    [Fact]
    public void RetryDiscovery_RequiresAbsoluteAdbPathAndPlainDeviceList()
    {
        string[] list = ["devices", "-l"];
        Assert.True(LocalAdbServer.CanRetryDiscovery(AdbPath, list, ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery("adb.exe", list, ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(@"C:\Emulator\HD-Adb.exe", list, ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(@"C:\Emulator\MuMuManager.exe", list, ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["-P", "5037", .. list], ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["devices"], ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["-s", "serial", "shell", "id"], ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["-s", "serial", "shell", "input", "tap", "1", "2"], ServerStartFailure));
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["connect", "localhost:5555"], ServerStartFailure));
    }

    [Theory]
    [InlineData("nox_adb.exe", "* daemon not running. starting it now on port 5037 *\r\nADB server didn't ACK")]
    [InlineData("adb_server.exe", "* daemon not running; starting now at tcp:127.0.0.1:5037\n* failed to start daemon")]
    [InlineData("ADB.EXE", "* daemon not running; starting now at tcp:5037\r\ncould not read ok from ADB Server")]
    public void RetryDiscovery_RecognizesDefaultDaemonFailuresAcrossClients(string file, string error)
        => Assert.True(LocalAdbServer.CanRetryDiscovery(Path.Combine(@"C:\Emulator", file), ["devices", "-l"], error));

    [Theory]
    [InlineData("error: device offline")]
    [InlineData("adb.exe: failed to check server version: cannot connect to daemon")]
    [InlineData("* daemon not running; starting now at tcp:5037\nerror: device unauthorized")]
    [InlineData("* failed to start daemon")]
    [InlineData("* daemon not running; starting now at tcp:5038\n* failed to start daemon")]
    [InlineData("* daemon not running; starting now at tcp:50370\n* failed to start daemon")]
    [InlineData("* daemon not running; starting now at tcp:192.0.2.1:5037\n* failed to start daemon")]
    public void RetryDiscovery_RejectsOtherErrorsAndPorts(string error)
    {
        Assert.False(LocalAdbServer.CanRetryDiscovery(AdbPath, ["devices", "-l"], error));
    }

    [Fact]
    public async Task FailedDeviceAction_IsNeverReplayedEvenWithTheSameDaemonError()
    {
        var service = new AdbService(AdbPath, new TestLog());
        var attempts = 0;
        service.ExecuteTextAsync = (_, _, _) =>
        {
            attempts++;
            return Task.FromResult((1, "", ServerStartFailure));
        };
        var error = await Assert.ThrowsAsync<AdbException>(() =>
            service.RunTextAsync(["-s", "serial", "shell", "input", "tap", "1", "2"], 1000, default));
        Assert.Contains("failed to start daemon", error.Message);
        Assert.Equal(1, attempts);
    }

    /// <summary>仅回放第一次枚举的原始错误，独立服务握手与后续枚举使用真实客户端，不干扰默认端口。</summary>
    [Fact]
    public async Task Occupied5037_DiscoveryReusesPrivatePortForTextAndBytes()
    {
        var path = Environment.GetEnvironmentVariable("GGEA_TEST_ADB_5037_CLIENT");
        if (string.IsNullOrWhiteSpace(path)) return;
        Assert.True(Path.IsPathFullyQualified(path) && File.Exists(path));
        Assert.Equal("adb.exe", Path.GetFileName(path), ignoreCase: true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var log = new TestLog();
        string[] list = ["devices", "-l"];
        Assert.Equal(list, await LocalAdbServer.RouteAsync(path, list, log, ct));
        var discovery = new AdbService(path, log);
        var execute = discovery.ExecuteTextAsync;
        var attempts = 0;
        discovery.ExecuteTextAsync = (args, timeoutMs, token) =>
        {
            if (++attempts == 1)
            {
                Assert.Equal(list, args);
                return Task.FromResult((1, "", ServerStartFailure));
            }
            Assert.True(args is ["-P", _, "devices", "-l"]);
            return execute(args, timeoutMs, token);
        };
        await discovery.ListDevicesAsync(ct);
        Assert.Equal(2, attempts);
        var route = await LocalAdbServer.RouteAsync(path, list, log, ct);
        Assert.True(route is ["-P", _, "devices", "-l"]);
        Assert.True(int.TryParse(route[1], out var port));
        Assert.InRange(port, 1, 65535);
        Assert.NotEqual(5037, port);
        string[] explicitPort = ["-P", "5038", .. list];
        Assert.Equal(explicitPort, await LocalAdbServer.RouteAsync(path, explicitPort, log, ct));
        Assert.Equal(new[] { "-P", route[1], "-s", "serial", "shell", "id" },
            await LocalAdbServer.RouteAsync(path, ["-s", "serial", "shell", "id"], log, ct));

        // 窗口刷新后可能重建服务对象，同一客户端仍须沿用首次检测选定的端口。
        var service = new AdbService(path, log);
        var text = await service.RunTextAsync(list, 10000, ct);
        var bytes = await service.RunBytesAsync(list, 10000, ct);
        Assert.StartsWith("List of devices attached", text);
        Assert.StartsWith("List of devices attached", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Equal(route, await LocalAdbServer.RouteAsync(path, list, log, ct));
    }

    /// <summary>监听端口必须属于预期进程，不能因为收到 ADB 样式回复就接受其他进程。</summary>
    [Fact]
    public void ServerPort_RequiresExpectedOwner()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(LocalAdbServer.OwnsListener(port, Environment.ProcessId));
            Assert.False(LocalAdbServer.OwnsListener(port, -1));
        }
        finally { listener.Stop(); }
    }

    /// <summary>释放专属服务的所有权会结束真实子进程，避免应用退出后遗留 ADB 服务。</summary>
    [Fact]
    public async Task OwnedServer_StopsWhenLifetimeHandleCloses()
    {
        using var child = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            Arguments = "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\"",
            UseShellExecute = false, CreateNoWindow = true
        })!;
        try
        {
            using (LocalAdbServer.CreateLifetimeJob(child)) Assert.False(child.HasExited);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(child.HasExited);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }

    /// <summary>非交互命令不继承宿主输入；文本与二进制命令都必须收到明确 EOF。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonInteractiveCommand_ReceivesClosedStandardInput(bool binary)
    {
        var service = new AdbService("powershell.exe", new TestLog());
        string[] args = ["-NoProfile", "-NonInteractive", "-Command",
            "if (-not [Console]::IsInputRedirected) { exit 9 }; $inputText=[Console]::In.ReadToEnd(); if ($inputText.Length -ne 0) { exit 8 }; [Console]::Out.Write('eof')"];
        if (binary)
            Assert.Equal("eof"u8.ToArray(), await service.RunBytesAsync(args, 5000, default));
        else
            Assert.Equal("eof", await service.RunTextAsync(args, 5000, default));
    }

    /// <summary>文本命令及二进制截图必须在取消返回时已退出，旧 token 不能再启动点击。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Command_CancelOrTimeout_ReapsProcess(bool binary, bool timeout)
    {
        var pidFile = Path.Combine(Path.GetTempPath(), $"ggea-process-{Guid.NewGuid():N}.txt");
        var service = new AdbService("powershell.exe", new TestLog());
        using var cts = new CancellationTokenSource();
        Process? child = null;
        try
        {
            var script = $"[IO.File]::WriteAllText('{pidFile}', [string]$PID); [Console]::Out.WriteLine('ready'); [Console]::Error.WriteLine('ready'); Start-Sleep -Seconds 60";
            string[] args = ["-NoProfile", "-NonInteractive", "-Command", script];
            Task command = binary
                ? service.RunBytesAsync(args, timeout ? 3000 : 30000, cts.Token)
                : service.RunTextAsync(args, timeout ? 3000 : 30000, cts.Token);
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(pidFile)) await Task.Delay(20, ready.Token);
            child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile)));
            Assert.False(child.HasExited);
            if (timeout)
                await Assert.ThrowsAsync<AdbException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
            else
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            Assert.True(child.HasExited);
            // 停止完成后新运行能正常工作；旧 token 仍保持失效。
            var restarted = await service.RunTextAsync(
                ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Write('new-session')"],
                10000, CancellationToken.None);
            Assert.Equal("new-session", restarted);
            cts.Cancel();
            // 若错误地启动了下一条进程，无效可执行文件将产生 AdbException 而非取消异常。
            var next = new AdbService("does-not-exist.exe", new TestLog());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.TapAsync("device", 1, 1, cts.Token));
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            File.Delete(pidFile);
        }
    }

    /// <summary>已取消的运行不得启动截图或滑动客户端。</summary>
    [Fact]
    public async Task AlreadyCanceled_DoesNotStartProcess()
    {
        var service = new AdbService("does-not-exist.exe", new TestLog());
        var ct = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ScreenshotAsync("device", ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SwipeAsync("device", 0, 0, 1, 1, 1000, ct));
    }
}
