using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GGEA.App.UI;

/// <summary>每个进程只接受当前 Windows 用户的本地命名管道连接，一次连接处理一条 UTF-8 JSON 指令。</summary>
internal static class LocalControlPipe
{
    internal sealed record Request(string Action, string? Serial = null, long After = 0, string? Session = null);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task ListenAsync(string name, Func<Request, Task<object>> dispatch, CancellationToken shutdown)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (!shutdown.IsCancellationRequested)
        {
            using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, security);
            await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                // 换行分帧；限制未完成请求的字节数与等待时间，客户端断开不影响任务。
                var buffer = new byte[4096];
                var used = 0;
                object response = new { ok = false, error = "invalid_request" };
                while (used < buffer.Length)
                {
                    int read = await pipe.ReadAsync(buffer.AsMemory(used), budget.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    var end = Array.IndexOf(buffer, (byte)'\n', used, read);
                    used += read;
                    if (end < 0) continue;
                    try
                    {
                        var request = JsonSerializer.Deserialize<Request>(buffer.AsSpan(0, end), Json);
                        if (request?.Action is not null) response = await dispatch(request).ConfigureAwait(false);
                    }
                    catch (JsonException) { }
                    break;
                }
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, Json) + "\n");
                await pipe.WriteAsync(bytes, budget.Token).ConfigureAwait(false);
            }
            catch (IOException) { /* 客户端可以在收到响应前主动断开。 */ }
            catch (OperationCanceledException) when (!shutdown.IsCancellationRequested) { }
        }
    }
}
