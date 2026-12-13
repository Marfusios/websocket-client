using System;
using System.Linq;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Websocket.Client.Tests.Integration
{
    // Bitfinex v2 public events and correlation IDs: https://docs.bitfinex.com/docs/ws-general
    public class WebsocketClientTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

        private static WebsocketClient CreateClient() => new(new Uri("wss://api-pub.bitfinex.com/ws/2"))
        {
            ConnectTimeout = Deadline,
            ErrorReconnectTimeout = null,
            ReconnectTimeout = null
        };

        private static IObservable<JsonElement> Events(WebsocketClient client, string name) =>
            client.MessageReceived.Where(m => m.Text != null)
                .Select(m => JsonSerializer.Deserialize<JsonElement>(m.Text))
                .Where(e => e.ValueKind == JsonValueKind.Object &&
                            e.TryGetProperty("event", out var value) && value.GetString() == name);

        private static Task<JsonElement> Greeting(WebsocketClient client) =>
            Events(client, "info").Where(e => e.TryGetProperty("version", out _))
                .FirstAsync().ToTask().WaitAsync(Deadline);

        [Fact]
        public async Task OnStarting_ShouldGetInfoResponse()
        {
            using var client = CreateClient();
            var greeting = Greeting(client);
            await client.StartOrFail();
            Assert.Equal(2, (await greeting).GetProperty("version").GetInt32());
        }

        [Fact]
        public async Task SendMessageBeforeStart_ShouldWorkAfterStart()
        {
            using var client = CreateClient();
            var replies = Events(client, "pong").Select(e => e.GetProperty("cid").GetInt32())
                .Take(7).ToArray().ToTask();
            for (var i = 1; i <= 4; i++)
                Assert.True(client.Send(Ping(i)));
            await client.StartOrFail();
            for (var i = 5; i <= 7; i++)
                Assert.True(client.Send(Ping(i)));

            Assert.Equal(Enumerable.Range(1, 7), (await replies.WaitAsync(Deadline)).OrderBy(id => id));
            static string Ping(int cid) => JsonSerializer.Serialize(new { @event = "ping", cid });
        }

        [Fact]
        public async Task Starting_MultipleTimes_ShouldKeepTheSameConnection()
        {
            using var client = CreateClient();
            var greeting = Greeting(client);
            await client.StartOrFail();
            await greeting;
            var socket = client.NativeClient;
            await client.StartOrFail();
            Assert.Same(socket, client.NativeClient);
            Assert.Equal(WebSocketState.Open, socket.State);
        }

        [Fact]
        public async Task DisabledReconnecting_ShouldAllowExplicitRestart()
        {
            using var client = CreateClient();
            client.IsReconnectionEnabled = false;
            var first = Greeting(client);
            await client.StartOrFail();
            await first;
            var socket = client.NativeClient;
            Assert.True(await client.StopOrFail(WebSocketCloseStatus.NormalClosure, "restart").WaitAsync(Deadline));
            var second = Greeting(client);
            await client.StartOrFail();
            await second;
            Assert.NotSame(socket, client.NativeClient);
        }

        [Fact]
        public async Task DisabledReconnecting_ShouldWorkAtRuntime()
        {
            using var client = CreateClient();
            var connections = 0;
            using var subscription = client.ReconnectionHappened.Subscribe(_ =>
            {
                if (Interlocked.Increment(ref connections) == 2)
                    client.IsReconnectionEnabled = false;
            });
            var first = Greeting(client);
            await client.StartOrFail();
            await first;
            var second = Greeting(client);
            client.ReconnectTimeout = TimeSpan.FromMilliseconds(500);
            await second;
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.Equal(2, Volatile.Read(ref connections));
        }

        [Fact]
        public async Task OnClose_ShouldWorkCorrectly()
        {
            using var client = CreateClient();
            var greeting = Greeting(client);
            var closed = client.DisconnectionHappened.FirstAsync().ToTask();
            await client.StartOrFail();
            await greeting;
            Assert.True(await client.StopOrFail(WebSocketCloseStatus.NormalClosure, "done").WaitAsync(Deadline));
            var info = await closed.WaitAsync(Deadline);
            Assert.Equal(DisconnectionType.ByUser, info.Type);
            Assert.Equal(client.NativeClient.CloseStatus, info.CloseStatus);
            Assert.Equal(WebSocketState.Closed, client.NativeClient.State);
            Assert.False(client.IsStarted);
        }
    }
}
