using F1Game.Api.Rooms;

namespace F1Game.Api;

public static class RoomSocket
{
    /// <summary>One WebSocket per browser tab: JSON text for lobby events, binary for inputs and snapshots.</summary>
    public static void MapRoomSocket(this WebApplication app, string[] allowedOrigins)
    {
        app.Map("/ws/rooms/{code}", async (HttpContext http, string code, string? token, string? name, RoomManager rooms) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) return Results.BadRequest("Expected a WebSocket.");
            var origin = http.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (rooms.Find(code) is not { } room) return Results.NotFound();
            if (token is not { Length: >= 16 and <= 64 } || !token.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return Results.BadRequest("A player token is required.");

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var conn = new Connection(socket, token);
            room.Join(conn, Room.CleanNickname(name) ?? "Driver");
            try
            {
                await conn.RunAsync(text =>
                {
                    room.OnText(conn, text);
                    return Task.CompletedTask;
                }, data => room.OnInput(conn, data), http.RequestAborted);
            }
            finally
            {
                room.Leave(conn);
            }
            return Results.Empty;
        }).ExcludeFromDescription();
    }
}
