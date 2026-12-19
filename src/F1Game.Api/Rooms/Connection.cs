using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace F1Game.Api.Rooms;

/// <summary>One browser's WebSocket. Sends go through a queue so the game loop never waits on the network.</summary>
public sealed class Connection(WebSocket socket, string token)
{
    private const int MaxMessage = 4096;
    private readonly Channel<(bool Binary, byte[] Data)> _out = Channel.CreateBounded<(bool, byte[])>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public string Token { get; } = token;
    public bool Open => socket.State == WebSocketState.Open;
    public bool NeedsFullSnapshot { get; set; } = true;
    public int PingMs { get; set; }
    public long PingSentAt { get; set; }

    public void SendText(string json) => _out.Writer.TryWrite((false, Encoding.UTF8.GetBytes(json)));
    public void SendBinary(byte[] data) => _out.Writer.TryWrite((true, data));

    public async Task RunAsync(Func<string, Task> onText, Action<ReadOnlyMemory<byte>> onBinary, CancellationToken ct)
    {
        var sender = SendLoopAsync(ct);
        var buffer = new byte[MaxMessage];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var count = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (count == buffer.Length)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too big", ct);
                        return;
                    }
                    result = await socket.ReceiveAsync(buffer.AsMemory(count), ct);
                    count += result.Count;
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType == WebSocketMessageType.Binary) onBinary(buffer.AsMemory(0, count));
                else await onText(Encoding.UTF8.GetString(buffer, 0, count));
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        finally
        {
            _out.Writer.TryComplete();
            await sender;
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
                catch (WebSocketException) { }
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (binary, data) in _out.Reader.ReadAllAsync(ct))
            {
                if (socket.State != WebSocketState.Open) break;
                await socket.SendAsync(data, binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text, true, ct);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    public void Close(string reason)
    {
        _out.Writer.TryComplete();
        _ = socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None).ContinueWith(_ => { });
    }
}
