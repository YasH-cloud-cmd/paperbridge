using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace PaperBridge;

internal static class Loopback
{
    internal const string Protocol = "paperprint.bridge.v1";
    internal const string Origin = "https://paperprint.app";
    internal const string AlternateOrigin = "https://paperprint.ink";
    internal const string WwwOrigin = "https://www.paperprint.app";
    internal const string WwwAlternateOrigin = "https://www.paperprint.ink";
    internal static bool IsPaperPrintOrigin(string? origin) => origin is Origin or AlternateOrigin or WwwOrigin or WwwAlternateOrigin;
    internal static bool IsFileTicketOrigin(string? origin) => origin is Origin or AlternateOrigin;
    internal const int Port = 17171;
    internal const string Path = "/bridge/v1";
    private const int MaxMessage = 256 * 1024;

    public static async Task<WebApplication> Start(Pairing? pairing = null, Action<int>? sessionChanged = null,
        PrintEngine? engine = null, int port = Port, Func<Pairing?>? currentPairing = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentUpgradedConnections = 8;
            options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var host = builder.Build();
        host.UseWebSockets();
        host.Run(context => Handle(context, currentPairing is null ? pairing : currentPairing(), sessionChanged, engine));
        try { await host.StartAsync().ConfigureAwait(false); return host; }
        catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task Handle(HttpContext context, Pairing? pairing, Action<int>? sessionChanged, PrintEngine? engine)
    {
        var request = context.Request;
        var origin = request.Headers.Origin.Count == 1 ? request.Headers.Origin[0] : null;
        if (request.Method != "GET" || request.Path.Value != Path || request.QueryString.HasValue || request.Scheme != "http" ||
            request.Host.Value != FormattableString.Invariant($"127.0.0.1:{context.Connection.LocalPort}") ||
            !IsPaperPrintOrigin(origin) ||
            !context.WebSockets.IsWebSocketRequest || !context.WebSockets.WebSocketRequestedProtocols.SequenceEqual([Protocol]))
        {
            context.Response.StatusCode = 403;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { SubProtocol = Protocol, DangerousEnableCompression = false });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sessionToken = timeout.Token;
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var authenticated = false;
        var sends = new SemaphoreSlim(1);
        Task? preparation = null;
        Task? capabilityRead = null;
        try
        {
            var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await Send(socket, new { v = 1, type = "hello", body = new {
                challenge, supportedVersions = new[] { 1 }, maxMessageBytes = MaxMessage,
                mode = pairing is null ? "diagnostics" : "pairing",
                installationId = pairing?.InstallationId, installationPublicKey = pairing?.PublicKey,
                keyFingerprint = pairing?.Fingerprint, paired = pairing?.IsPaired } }, timeout.Token);
            using var first = await Read(socket, timeout.Token);
            if (first is null) return;
            if (!ValidEnvelope(first.RootElement, out var requestId)) throw new JsonException("Invalid envelope");
            var body = first.RootElement.GetProperty("body");
            Pairing.Session? session = null;
            if (pairing is not null && first.RootElement.GetProperty("type").GetString() == "authenticate" &&
                body.EnumerateObject().Select(field => field.Name).SequenceEqual(["grant"]) &&
                body.GetProperty("grant").ValueKind == JsonValueKind.String)
            {
                // A signed pairing grant may wait for explicit desktop interaction.
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                session = await pairing.Authenticate(body.GetProperty("grant").GetString()!, challenge, timeout.Token, origin!);
            }

            if (session is null)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                await Error(socket, requestId, "AUTH_REQUIRED", pairing is null ? "No PaperPrint signing key configured." : "A valid shop grant is required.", timeout.Token);
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Authentication required", timeout.Token);
                return;
            }

            timeout.CancelAfter(session.Expires - DateTimeOffset.UtcNow);
            await Send(socket, new { v = 1, type = "authenticated", requestId, body = new {
                sessionExpiresAt = session.Expires, sessionExpiresUnix = session.Expires.ToUnixTimeSeconds(),
                proof = session.Proof, browserChallenge = session.BrowserChallenge } }, timeout.Token);
            authenticated = true;
            sessionChanged?.Invoke(1);
            while (!timeout.IsCancellationRequested)
            {
                using var next = await Read(socket, timeout.Token, sends);
                if (next is null) return;
                if (!ValidEnvelope(next.RootElement, out requestId)) throw new JsonException("Invalid envelope");
                var type = next.RootElement.GetProperty("type").GetString()!;
                var commandBody = next.RootElement.GetProperty("body");
                if (type == "jobs.prepare" && preparation is not { IsCompleted: false })
                    preparation = Dispatch(type, requestId, commandBody.Clone());
                else if (type == "printers.capabilities" && capabilityRead is not { IsCompleted: false })
                    capabilityRead = Dispatch(type, requestId, commandBody.Clone());
                else if (type == "jobs.prepare")
                    await Dispatch(type, requestId, commandBody, preparationAllowed: false).ConfigureAwait(false);
                else if (type == "printers.capabilities")
                    await Reply(requestId, new("error", new { code = "PRINTER_TIMEOUT", retryClass = "operator",
                        details = "Windows has not reported the printer yet." })).ConfigureAwait(false);
                else
                    await Dispatch(type, requestId, commandBody).ConfigureAwait(false);
            }

            async Task Dispatch(string type, Guid id, JsonElement body, bool preparationAllowed = true)
            {
                try
                {
                    var received = Stopwatch.GetTimestamp();
                    var reply = await ShopProtocol.Handle(type, body, pairing!, session, engine, sessionToken, preparationAllowed).ConfigureAwait(false);
                    BridgeTiming.Elapsed("command", received);
                    await Reply(id, reply).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) when (!sessionToken.IsCancellationRequested) { socket.Abort(); }
                catch (WebSocketException) { }
                catch (Exception) { if (!sessionToken.IsCancellationRequested) socket.Abort(); }
            }

            async Task Reply(Guid id, ShopProtocol.Reply reply)
            {
                await sends.WaitAsync(sessionToken).ConfigureAwait(false);
                try { await Send(socket, new { v = 1, type = reply.Type, requestId = id, body = reply.Body }, sessionToken); }
                finally { sends.Release(); }
            }
        }
        catch (JsonException)
        {
            await CloseOutput(socket, WebSocketCloseStatus.InvalidPayloadData, "Invalid JSON envelope", timeout.Token, sends);
        }
        catch (OperationCanceledException) { socket.Abort(); }
        catch (WebSocketException) { socket.Abort(); }
        finally
        {
            timeout.Cancel();
            var pending = Task.WhenAll(preparation ?? Task.CompletedTask, capabilityRead ?? Task.CompletedTask);
            // A driver call may still be unwinding after the socket goes away.
            // The dispatch catches all failures and its cancellation prevents a late send.
            try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (TimeoutException) { }
            if (authenticated) sessionChanged?.Invoke(-1);
        }
    }

    private static async Task<JsonDocument?> Read(WebSocket socket, CancellationToken token, SemaphoreSlim? sends = null)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await CloseOutput(socket, WebSocketCloseStatus.NormalClosure, null, token, sends);
                return null;
            }
            if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaxMessage)
            {
                await CloseOutput(socket, WebSocketCloseStatus.PolicyViolation, "Invalid frame", token, sends);
                return null;
            }
            message.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonDocument.Parse(message.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
    }

    private static async Task CloseOutput(WebSocket socket, WebSocketCloseStatus status, string? detail,
        CancellationToken token, SemaphoreSlim? sends)
    {
        if (sends is not null) await sends.WaitAsync(token);
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(status, detail, token);
        }
        finally { sends?.Release(); }
    }

    private static bool ValidEnvelope(JsonElement element, out Guid id)
    {
        id = default;
        return element.ValueKind == JsonValueKind.Object &&
            element.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).SequenceEqual(["body", "requestId", "type", "v"]) &&
            element.GetProperty("v").ValueKind == JsonValueKind.Number && element.GetProperty("v").TryGetInt32(out var version) && version == 1 &&
            element.GetProperty("body").ValueKind == JsonValueKind.Object && element.GetProperty("type").ValueKind == JsonValueKind.String &&
            element.GetProperty("requestId").ValueKind == JsonValueKind.String && element.GetProperty("requestId").TryGetGuid(out id);
    }

    private static Task Send(WebSocket socket, object payload, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(payload, WireJson)), WebSocketMessageType.Text, true, token);

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static Task Error(WebSocket socket, Guid requestId, string code, string details, CancellationToken token) =>
        Send(socket, new { v = 1, type = "error", requestId, body = new { code, retryClass = "never", details } }, token);
}
