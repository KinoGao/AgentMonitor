using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace AgentMonitor.Core;

public static class PipeProtocol
{
    public const string Name = "AgentMonitor.Control.v1";
    public static async Task Send<T>(Stream stream, T message, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json.Options);
        if (bytes.Length > 8 * 1024 * 1024) throw new InvalidDataException("响应过大。");
        var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token); await stream.WriteAsync(bytes, token); await stream.FlushAsync(token);
    }
    public static async Task<T> Receive<T>(Stream stream, int maximum, CancellationToken token)
    {
        var header = new byte[4]; await stream.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 2 || length > maximum) throw new InvalidDataException("无效的消息长度。");
        var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<T>(bytes, Json.Options) ?? throw new InvalidDataException("无效的消息。");
    }
    public static async Task<Response> Call(Request request, int timeoutMs = 5000, string pipeName = Name)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token);
        await Send(pipe, request, timeout.Token);
        var reply = await Receive<Response>(pipe, 8 * 1024 * 1024, timeout.Token);
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "后台命令失败。");
        return reply;
    }

    public static async Task Serve(string userSid, Func<Request, Task<Response>> handle, CancellationToken stop, string pipeName = Name)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        // Explicitly deny network logons. The installer binds controls to its local user.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(userSid) })
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (!stop.IsCancellationRequested)
        {
            await using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security);
            try
            {
                await pipe.WaitForConnectionAsync(stop);
                using var requestTime = CancellationTokenSource.CreateLinkedTokenSource(stop); requestTime.CancelAfter(TimeSpan.FromSeconds(15));
                var request = await Receive<Request>(pipe, 1024 * 1024, requestTime.Token);
                Response response;
                try { response = await handle(request); }
                catch (Exception ex) { response = new() { Ok = false, Error = ex.Message }; }
                await Send(pipe, response, requestTime.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException) { /* disconnect; accept the next client */ }
        }
    }
}
