using GGEA.App.Device;

namespace GGEA.Tests;

/// <summary>回放打开游戏的实际命令边界。启动成功、失败和取消都不得再投递第二次启动。</summary>
public sealed class AdbAppLaunchTests
{
    private const string Serial = "127.0.0.2:5557";
    private const string Package = "com.bandainamcoent.gget_WW";
    private const string Component = Package + "/com.unity3d.player.UnityPlayerActivity";
    private const string Intent = "-a android.intent.action.MAIN -c android.intent.category.LAUNCHER";
    private const string Resolved = "priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false\r\n" + Component + "\r\n";
    private const string Started = "Starting: Intent { act=android.intent.action.MAIN cat=[android.intent.category.LAUNCHER] cmp=" + Component + " }\r\n";

    private static string Display(int number) => $"Display #{number} (activities from top to bottom):\n  topResumedActivity=ActivityRecord{{a u0 {Package}/.Main t1}}";

    // 保留生产命令路由、退出码和 stderr 合并，只替换最底层进程，不枚举本机模拟器。
    private sealed class Replay : IAdbExecutionObserver
    {
        internal readonly List<string> Commands = [];
        internal int Completed;
        internal Func<string> Displays = () => "";
        internal Func<string> Resolve = () => Resolved;
        internal Func<string> Start = () => Started;
        internal string StartError = "";
        internal bool MissingCmd;

        internal Task Launch(CancellationToken ct = default)
        {
            var adb = new AdbService("fixture-adb.exe", new TestLog(), emulatorPath: "Z:/missing/MuMuManager.exe")
            {
                ExecutionObserver = this,
                ExecuteTextAsync = (args, _, _) =>
                {
                    Assert.Equal(new[] { "-s", Serial, "shell" }, args.Take(3));
                    var command = string.Join(" ", args.Skip(3));
                    Commands.Add(command);
                    return Task.FromResult(args[3] switch
                    {
                        "dumpsys" => (0, Displays(), ""),
                        "cmd" when MissingCmd => (127, "", "/system/bin/sh: cmd: inaccessible or not found"),
                        "cmd" or "pm" => (0, Resolve(), ""),
                        "am" => (0, Start(), StartError),
                        "monkey" => (127, "", "/system/bin/sh: monkey: inaccessible or not found"),
                        _ => throw new InvalidOperationException(command)
                    });
                }
            };
            return adb.LaunchAppAsync(Serial, Package, ct);
        }

        public void OnInputCompleted(string serial) { Assert.Equal(Serial, serial); Completed++; }
        public Task<byte[]> OnScreenshotAsync(string serial, byte[] png, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(-1, "")]
    [InlineData(0, "Warning: Activity not started, its current task has been brought to the front")]
    [InlineData(10, "Warning: Activity not started, intent has been delivered to currently running top-most instance.")]
    public async Task StartsOnceWithoutMonkeyOnSelectedDisplay(int display, string warning)
    {
        var replay = new Replay { Displays = () => display < 0 ? "" : Display(display), Start = () => Started + warning };
        await replay.Launch();
        var target = display > 0 ? $"--display {display} " : "";
        Assert.Equal(new[] { $"cmd package resolve-activity --brief {Intent} {Package}", $"am start {target}{Intent} -n {Component}" },
            replay.Commands.Where(s => !s.StartsWith("dumpsys ")));
        Assert.Equal(1, replay.Completed);
    }

    [Fact]
    public async Task MissingCmdOnlyRetriesReadOnlyResolutionAndQuotesNestedActivity()
    {
        var replay = new Replay
        {
            MissingCmd = true,
            Resolve = () => Package + "/.Outer$Game",
            Start = () => Started.Replace(Component, Package + "/" + Package + ".Outer$Game")
        };
        await replay.Launch();
        Assert.Contains($"pm resolve-activity --brief {Intent} {Package}", replay.Commands);
        Assert.Equal($"am start {Intent} -n '{Package}/.Outer$Game'", Assert.Single(replay.Commands, s => s.StartsWith("am ")));
        Assert.Equal(1, replay.Completed);
    }

    [Theory]
    [InlineData("No activity found")]
    [InlineData("com.other.game/.Main")]
    [InlineData(Component + "\n" + Package + "/.Other")]
    [InlineData(Component + "; command")]
    public async Task MissingWrongOrAmbiguousLauncherNeverStarts(string resolved)
    {
        var replay = new Replay { Resolve = () => resolved };
        await Assert.ThrowsAsync<AdbException>(() => replay.Launch());
        Assert.All(replay.Commands, s => Assert.True(s.StartsWith("dumpsys ") || s.StartsWith("cmd ")));
        Assert.Equal(0, replay.Completed);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Starting: Intent { cmp=com.other/.Game }", "")]
    [InlineData("Starting: Intent { cmp=com.other/.Game cmp=" + Component + " }", "")]
    [InlineData(Started + "Error: Activity not started, unable to resolve Intent", "")]
    [InlineData(Started, "java.lang.SecurityException: Permission Denial")]
    public async Task ZeroExitDoesNotHideAnUnconfirmedLaunch(string output, string error)
    {
        var replay = new Replay { Start = () => output, StartError = error };
        await Assert.ThrowsAsync<AdbException>(() => replay.Launch());
        Assert.Single(replay.Commands, s => s.StartsWith("am ") || s.StartsWith("monkey "));
        Assert.Equal(0, replay.Completed);
    }

    [Fact]
    public async Task CancellationOrDisplayChangeDuringResolutionStopsBeforeLaunch()
    {
        using var cts = new CancellationTokenSource();
        var canceled = new Replay { Resolve = () => { cts.Cancel(); return Resolved; } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.Launch(cts.Token));
        var screen = 0;
        var changed = new Replay { Displays = () => Display(screen), Resolve = () => { screen = 8; return Resolved; } };
        await Assert.ThrowsAsync<AdbException>(() => changed.Launch());
        Assert.DoesNotContain(canceled.Commands.Concat(changed.Commands), s => s.StartsWith("am ") || s.StartsWith("monkey "));
    }
}
