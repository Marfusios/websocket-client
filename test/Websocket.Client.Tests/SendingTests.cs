using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Websocket.Client.Exceptions;
using Websocket.Client.Tests.TestServer;
using Xunit;
using Xunit.Abstractions;

namespace Websocket.Client.Tests
{
    public class SendingTests
    {
        private readonly TestContext<SimpleStartup> _context;
        private readonly ITestOutputHelper _output;

        public SendingTests(ITestOutputHelper output)
        {
            _output = output;
            _context = new TestContext<SimpleStartup>(_output);
        }

        [Fact]
        public async Task SendMessageBeforeStart_ShouldWorkAfterStart()
        {
            using var client = _context.CreateClient();
            string received = null;
            var receivedCount = 0;
            var receivedEvent = new ManualResetEvent(false);

            client.Send("ping");
            client.Send("ping");
            client.Send("ping");
            client.Send("ping");

            client
                .MessageReceived
                .Where(x => x.Text.ToLower().Contains("pong"))
                .Subscribe(msg =>
                {
                    receivedCount++;
                    received = msg.Text;

                    if (receivedCount >= 7)
                        receivedEvent.Set();
                });

            await client.Start();

            client.Send("ping");
            client.Send("ping");
            client.Send("ping");

            receivedEvent.WaitOne(TimeSpan.FromSeconds(30));

            Assert.NotNull(received);
        }

        [Fact]
        public async Task SendBinaryMessage_ShouldWork()
        {
            using var client = _context.CreateClient();
            byte[] received = null;
            var receivedEvent = new ManualResetEvent(false);

            client.MessageReceived
                .Where(x => x.MessageType == WebSocketMessageType.Binary)
                .Subscribe(msg =>
                {
                    received = msg.Binary;
                    receivedEvent.Set();
                });

            await client.Start();
            client.Send([10, 14, 15, 16]);

            receivedEvent.WaitOne(TimeSpan.FromSeconds(30));

            Assert.NotNull(received);
            Assert.Equal(4, received.Length);
            Assert.Equal(14, received[1]);
        }

        [Fact]
        public async Task SendArraySegmentMessage_ShouldWork()
        {
            using var client = _context.CreateClient();
            byte[] received = null;
            var receivedEvent = new ManualResetEvent(false);

            client.MessageReceived
                .Where(x => x.MessageType == WebSocketMessageType.Binary)
                .Subscribe(msg =>
                {
                    received = msg.Binary;
                    receivedEvent.Set();
                });

            await client.Start();
            client.Send(new ArraySegment<byte>([10, 14, 15, 16]));

            receivedEvent.WaitOne(TimeSpan.FromSeconds(30));

            Assert.NotNull(received);
            Assert.Equal(4, received.Length);
            Assert.Equal(14, received[1]);
        }

        [Fact]
        public async Task SendSequenceMessage_ShouldWork()
        {
            using var client = _context.CreateClient();
            byte[] received = null;
            var receivedEvent = new ManualResetEvent(false);

            client.MessageReceived
                .Where(x => x.MessageType == WebSocketMessageType.Binary)
                .Subscribe(msg =>
                {
                    received = msg.Binary;
                    receivedEvent.Set();
                });

            await client.Start();
            client.Send(new ReadOnlySequence<byte>([10, 14, 15, 16]));

            receivedEvent.WaitOne(TimeSpan.FromSeconds(30));

            Assert.NotNull(received);
            Assert.Equal(4, received.Length);
            Assert.Equal(14, received[1]);
        }

        [Theory]
        [Trait("Cat", "Sending")]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 8192)]
        [InlineData(true, 8192)]
        [InlineData(false, 8193)]
        [InlineData(true, 8193)]
        public async Task Sequence_SendPreservesPayloadAndCompletesOnlyLastFrame(bool text, int length)
        {
            var expectedFrames = length <= 8192 ? 1 : 2;
            var socket = new RecordingWebSocket(expectedFrames);
            using var client = new WebsocketClient(new Uri("ws://localhost"), null,
                (_, _) => Task.FromResult<WebSocket>(socket));
            await client.StartOrFail();
            var first = Encoding.UTF8.GetBytes(new string('a', length / 2));
            var last = Encoding.UTF8.GetBytes(new string('b', length - first.Length));
            var sequence = CreateSequence(first, last);
            Assert.True(text ? client.SendAsText(sequence) : client.Send(sequence));
            await socket.WaitForSendsAsync();
            var frames = socket.SentFrames;
            Assert.Equal(expectedFrames, frames.Count);
            Assert.All(frames, f => Assert.Equal(text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, f.MessageType));
            Assert.True(frames[^1].EndOfMessage);
            if (expectedFrames == 2)
            {
                Assert.False(frames[0].EndOfMessage);
                Assert.Equal(first, frames[0].Payload);
                Assert.Equal(last, frames[1].Payload);
            }
            else
            {
                Assert.Equal(first.Concat(last), frames[0].Payload);
            }
        }

        [Fact]
        [Trait("Cat", "Sending")]
        public void Send_RejectsDefaultStructsAndAcceptsBackedEmptyPayloads()
        {
            using var client = new WebsocketClient(new Uri("ws://localhost"));
            Assert.Throws<WebsocketBadInputException>(() => client.Send((byte[])null));
            Assert.Throws<WebsocketBadInputException>(() => client.SendAsText((byte[])null));
            Assert.Throws<WebsocketBadInputException>(() => client.Send(default(ArraySegment<byte>)));
            Assert.Throws<WebsocketBadInputException>(() => client.SendAsText(default(ArraySegment<byte>)));
            Assert.Throws<WebsocketBadInputException>(() => client.Send(default(ReadOnlySequence<byte>)));
            Assert.Throws<WebsocketBadInputException>(() => client.SendAsText(default(ReadOnlySequence<byte>)));
            Assert.True(client.Send(ArraySegment<byte>.Empty));
            Assert.True(client.SendAsText(ArraySegment<byte>.Empty));
            Assert.True(client.Send(ReadOnlySequence<byte>.Empty));
            Assert.True(client.SendAsText(ReadOnlySequence<byte>.Empty));
        }

        [Fact]
        [Trait("Cat", "Sending")]
        public async Task SendAsText_PreservesUtf8AcrossEmptyAndSplitSegments()
        {
            var socket = new RecordingWebSocket(expectedSendFrames: 1);
            using var client = new WebsocketClient(new Uri("ws://localhost"), null,
                (_, _) => Task.FromResult<WebSocket>(socket));
            await client.StartOrFail();
            var bytes = Encoding.UTF8.GetBytes("€");
            Assert.True(client.SendAsText(CreateSequence([], bytes[..1], [], bytes[1..], [])));
            await socket.WaitForSendsAsync();
            var frame = Assert.Single(socket.SentFrames);
            Assert.True(frame.EndOfMessage);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            Assert.Equal(bytes, frame.Payload);
        }

        [Theory]
        [Trait("Cat", "Sending")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PendingSequenceWrite_HoldsSendLockAndAllowsNextSendAfterCompletion(bool fail)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var socket = new RecordingWebSocket(expectedSendFrames: fail ? 1 : 2)
            {
                BeforeRecord = async token =>
                {
                    if (!entered.TrySetResult()) return;
                    await release.Task.WaitAsync(token);
                    if (fail) throw new WebSocketException("write failed");
                }
            };
            using var client = new WebsocketClient(new Uri("ws://localhost"), null,
                (_, _) => Task.FromResult<WebSocket>(socket));
            await client.StartOrFail();
            Assert.True(client.SendAsText(CreateSequence([65], [66])));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var next = client.SendInstant("next");
            Assert.False(next.IsCompleted);
            Assert.Empty(socket.SentFrames);
            release.SetResult();
            await next.WaitAsync(TimeSpan.FromSeconds(5));

            var frames = socket.SentFrames;
            Assert.Equal(fail ? 1 : 2, frames.Count);
            if (!fail) Assert.Equal(new byte[] { 65, 66 }, frames[0].Payload);
            Assert.Equal("next", Encoding.UTF8.GetString(frames[^1].Payload));
        }

        [Fact]
        [Trait("Cat", "Sending")]
        public async Task SendAsText_PreservesNonArrayMemoryAndOffsets()
        {
            using var memory = new TestMemoryManager();
            var socket = new RecordingWebSocket(expectedSendFrames: 2);
            using var client = new WebsocketClient(new Uri("ws://localhost"), null,
                (_, _) => Task.FromResult<WebSocket>(socket));
            await client.StartOrFail();

            Assert.True(client.SendAsText(new ReadOnlySequence<byte>(memory.Memory.Slice(1, 2))));
            Assert.True(client.SendAsText(new ArraySegment<byte>(new byte[] { 0, 65, 66, 0 }, 1, 2)));
            await socket.WaitForSendsAsync();

            Assert.Equal(2, socket.SentFrames.Count);
            Assert.All(socket.SentFrames, frame =>
            {
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                Assert.True(frame.EndOfMessage);
                Assert.Equal(new byte[] { 65, 66 }, frame.Payload);
            });
        }

        private sealed class TestMemoryManager : MemoryManager<byte>
        {
            private readonly byte[] _bytes = { 0, 65, 66, 0 };
            public override Span<byte> GetSpan() => _bytes;
            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
            public override void Unpin() { }
            protected override void Dispose(bool disposing) { }
        }

        [Fact]
        [Trait("Cat", "Sending")]
        public async Task SendAsText_AllBinaryPayloadOverloads_ShouldSendTextFrames()
        {
            using var client = _context.CreateClient();
            var receivedCount = 0;
            var receivedEvent = new ManualResetEvent(false);

            client.MessageReceived
                .Where(x => x.Text == "pong")
                .Subscribe(_ =>
                {
                    if (Interlocked.Increment(ref receivedCount) >= 3)
                        receivedEvent.Set();
                });

            await client.Start();

            var payload = Encoding.UTF8.GetBytes("ping");
            Assert.True(client.SendAsText(payload));
            Assert.True(client.SendAsText(new ArraySegment<byte>(payload)));
            Assert.True(client.SendAsText(CreateSequence([112, 105], [110, 103])));

            receivedEvent.WaitOne(TimeSpan.FromSeconds(30));

            Assert.Equal(3, receivedCount);
        }

        [Fact]
        public async Task SendMessageAfterDispose_ShouldDoNothing()
        {
            using var client = _context.CreateClient();
            string received = null;
            var receivedCount = 0;
            var receivedEvent = new ManualResetEvent(false);

            client
                .MessageReceived
                .Where(x => x.Text.ToLower().Contains("pong"))
                .Subscribe(msg =>
                {
                    receivedCount++;
                    received = msg.Text;

                    if (receivedCount >= 3)
                        receivedEvent.Set();
                });

            await client.Start();

            client.Send("ping");
            client.Send("ping");
            client.Send("ping");

            await Task.Delay(100);
            receivedEvent.WaitOne(TimeSpan.FromSeconds(Debugger.IsAttached ? 30 : 3));

            client.Dispose();

            await Task.Delay(200);

            client.Send("ping");
            await client.SendInstant("ping");

            await Task.Delay(100);

            Assert.NotNull(received);
            Assert.Equal(3, receivedCount);
        }

        private static ReadOnlySequence<byte> CreateSequence(params byte[][] segments)
        {
            var first = new BufferSegment(segments[0]);
            var last = first;

            for (var i = 1; i < segments.Length; i++)
            {
                last = last.Append(segments[i]);
            }

            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
        {
            public BufferSegment(ReadOnlyMemory<byte> memory)
            {
                Memory = memory;
            }

            public BufferSegment Append(ReadOnlyMemory<byte> memory)
            {
                var segment = new BufferSegment(memory)
                {
                    RunningIndex = RunningIndex + Memory.Length
                };

                Next = segment;
                return segment;
            }
        }

        private sealed class RecordingWebSocket : WebSocket
        {
            private readonly int _expectedSendFrames;
            private readonly List<SentFrame> _sentFrames = new List<SentFrame>();
            private readonly TaskCompletionSource<bool> _sendFramesReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private WebSocketState _state = WebSocketState.Open;

            public RecordingWebSocket(int expectedSendFrames)
            {
                _expectedSendFrames = expectedSendFrames;
            }

            public IReadOnlyList<SentFrame> SentFrames
            {
                get
                {
                    lock (_sentFrames)
                    {
                        return _sentFrames.ToArray();
                    }
                }
            }

            public override WebSocketCloseStatus? CloseStatus { get; }

            public override string CloseStatusDescription { get; }

            public override WebSocketState State => _state;

            public override string SubProtocol => null;

            public Task WaitForSendsAsync()
            {
                return _sendFramesReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            public override void Abort()
            {
                _state = WebSocketState.Aborted;
            }

            public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
            {
                _state = WebSocketState.Closed;
                return Task.CompletedTask;
            }

            public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
            {
                _state = WebSocketState.CloseSent;
                return Task.CompletedTask;
            }

            public override void Dispose()
            {
                _state = WebSocketState.Closed;
            }

            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            {
                RecordSend(new ReadOnlyMemory<byte>(buffer.Array, buffer.Offset, buffer.Count), messageType, endOfMessage);
                return Task.CompletedTask;
            }

            public Func<CancellationToken, Task> BeforeRecord { get; init; }

            public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            {
                // Consume the bytes only once the transport is ready to complete the write.
                if (BeforeRecord != null) await BeforeRecord(cancellationToken);
                RecordSend(buffer, messageType, endOfMessage);
            }

            private void RecordSend(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage)
            {
                lock (_sentFrames)
                {
                    _sentFrames.Add(new SentFrame(buffer.ToArray(), messageType, endOfMessage));

                    if (_sentFrames.Count >= _expectedSendFrames)
                    {
                        _sendFramesReached.TrySetResult(true);
                    }
                }
            }
        }

        private sealed class SentFrame
        {
            public SentFrame(byte[] payload, WebSocketMessageType messageType, bool endOfMessage)
            {
                Payload = payload;
                MessageType = messageType;
                EndOfMessage = endOfMessage;
            }

            public byte[] Payload { get; }

            public WebSocketMessageType MessageType { get; }

            public bool EndOfMessage { get; }
        }
    }
}
