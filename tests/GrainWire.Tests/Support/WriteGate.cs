using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace GrainWire.Tests.Support;

/// <summary>
/// Holds back what a server writes to the connections a test names, as the network does for a client that has stopped
/// reading, but from the moment the test says and from the first byte on: how much the network would take before that,
/// which no test can know, does not matter. A connection is one of these when its URL has the query
/// <see cref="Query"/>.
/// </summary>
public sealed class WriteGate
{
    /// <summary>The query of the URL a client connects with, whose connection the gate is for.</summary>
    public const string Query = "?write-gate";

    private volatile TaskCompletionSource? _closed;

    /// <summary>Adds the gate to a server. It comes after the WebSocket middleware.</summary>
    public void AddTo(WebApplication app) => app.Use((context, next) =>
    {
        if (context.Request.QueryString.Value == Query && context.Features.Get<IHttpWebSocketFeature>() is { } webSockets)
        {
            context.Features.Set<IHttpWebSocketFeature>(new GatedFeature(this, webSockets));
        }

        return next(context);
    });

    /// <summary>Holds back every write that begins from now on.</summary>
    public void Close() => _closed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets the writes held back, and all later ones, go on.</summary>
    public void Open()
    {
        TaskCompletionSource? closed = _closed;
        _closed = null;
        closed?.TrySetResult();
    }

    private sealed class GatedFeature(WriteGate gate, IHttpWebSocketFeature inner) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;

        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => new GatedWebSocket(gate, await inner.AcceptAsync(context));
    }

    private sealed class GatedWebSocket(WriteGate gate, WebSocket inner) : WebSocket
    {
        // Never disposed: it has no timer, and an abort can come at any time.
        private readonly CancellationTokenSource _aborted = new();

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort()
        {
            inner.Abort();
            _aborted.Cancel();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

        public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (gate._closed is { } closed)
            {
                // A write that hangs ends when the connection is aborted, as on a real socket.
                using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _aborted.Token);
                await closed.Task.WaitAsync(ended.Token);
            }

            await inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }
    }
}
