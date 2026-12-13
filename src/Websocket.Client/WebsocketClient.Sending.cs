using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Net.WebSockets;
#if NETSTANDARD2_0
using System.Runtime.InteropServices;
#endif
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Websocket.Client
{
    public partial class WebsocketClient
    {
        // A stopped client or a failed connection attempt retires the whole pair.
        // Old writers and readers can never access a subsequent attempt's messages.
        private volatile SendQueues? _queues = new SendQueues();

        private sealed class SendQueues
        {
            public readonly Channel<RequestMessage> Text = CreateQueue<RequestMessage>();
            public readonly Channel<ReadOnlySequence<byte>> Binary = CreateQueue<ReadOnlySequence<byte>>();
            public volatile TaskCompletionSource<Connection?> Ready = NewReadySignal();
            public volatile Task? TextSender;
            public volatile Task? BinarySender;
            public long QueuedBytes;

            private static Channel<T> CreateQueue<T>() =>
                Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
        }

        /// <inheritdoc />
        public bool TextSenderRunning => _queues?.TextSender?.IsCompleted == false;

        /// <inheritdoc />
        public bool BinarySenderRunning => _queues?.BinarySender?.IsCompleted == false;

        /// <summary>
        /// Send text message to the websocket channel. 
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Text message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool Send(string message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(RequestMessage.TextMessage(message));
        }

        /// <summary>
        /// Send binary message to the websocket channel. 
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Binary message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool Send(byte[] message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(new ReadOnlySequence<byte>(message));
        }

        /// <summary>
        /// Send binary message to the websocket channel. 
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Binary message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool Send(ArraySegment<byte> message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(new ReadOnlySequence<byte>(message));
        }

        /// <summary>
        /// Send binary message to the websocket channel. 
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Binary message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool Send(ReadOnlySequence<byte> message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(message);
        }

        /// <summary>
        /// Send text message to the websocket channel. 
        /// It doesn't use a sending queue, 
        /// beware of issue while sending two messages in the exact same time 
        /// on the full .NET Framework platform
        /// </summary>
        /// <param name="message">Message to be sent</param>
        public Task SendInstant(string message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return SendInstantInternal(RequestMessage.TextMessage(message));
        }

        /// <summary>
        /// Send binary message to the websocket channel. 
        /// It doesn't use a sending queue, 
        /// beware of issue while sending two messages in the exact same time 
        /// on the full .NET Framework platform
        /// </summary>
        /// <param name="message">Message to be sent</param>
        public Task SendInstant(byte[] message)
        {
            return SendInstantInternal(message);
        }

        /// <summary>
        /// Send already converted text message to the websocket channel. 
        /// Use this method to avoid double serialization of the text message.
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool SendAsText(byte[] message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(RequestMessage.BinaryMessage(message));
        }

        /// <summary>
        /// Send already converted text message to the websocket channel. 
        /// Use this method to avoid double serialization of the text message.
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool SendAsText(ArraySegment<byte> message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(RequestMessage.BinarySegmentMessage(message));
        }

        /// <summary>
        /// Send already converted text message to the websocket channel. 
        /// Use this method to avoid double serialization of the text message.
        /// It inserts the message to the queue and actual sending is done on another thread
        /// </summary>
        /// <param name="message">Message to be sent</param>
        /// <returns>true if the message was written to the queue</returns>
        public bool SendAsText(ReadOnlySequence<byte> message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            return Enqueue(RequestMessage.BinarySequenceMessage(message));
        }

        /// <summary>
        /// Stream/publish fake message (via 'MessageReceived' observable).
        /// Use for testing purposes to simulate a server message. 
        /// </summary>
        /// <param name="message">Message to be streamed</param>
        public void StreamFakeMessage(ResponseMessage message)
        {
            Validations.Validations.ValidateInput(message, nameof(message));

            Publish(_messageReceivedSubject, message);
        }


        private const long QueueBudget = 64L * 1024 * 1024;

        private static TaskCompletionSource<Connection?> NewReadySignal() =>
            new TaskCompletionSource<Connection?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Account for small and empty items too, so both item count and payload are bounded.
        private static long Cost(ReadOnlySequence<byte> message) => Math.Max(256, message.Length);
        private static long Cost(RequestMessage message) =>
            Math.Max(256, message.Text == null ? message.Bytes.Length : 2L * message.Text.Length);

        private bool Enqueue(RequestMessage message)
        {
            var queues = _queues;
            return queues != null && TryEnqueue(queues, queues.Text.Writer, message, Cost(message));
        }

        private bool Enqueue(ReadOnlySequence<byte> message)
        {
            var queues = _queues;
            return queues != null && TryEnqueue(queues, queues.Binary.Writer, message, Cost(message));
        }

        private static bool TryEnqueue<T>(SendQueues queues, ChannelWriter<T> writer, T message, long cost)
        {
            if (cost > QueueBudget)
                return false;

            if (Interlocked.Add(ref queues.QueuedBytes, cost) <= QueueBudget && writer.TryWrite(message))
                return true;

            Interlocked.Add(ref queues.QueuedBytes, -cost);
            return false;
        }

        // Called with _stateGate held. Each channel has exactly one reader.
        private void StartSenders(Connection connection)
        {
            var queues = _queues!;
            if (queues.TextSender == null)
            {
                queues.TextSender = Task.Run(() => SendFromQueue(queues, queues.Text.Reader, Cost, SendInternal));
                queues.BinarySender = Task.Run(() => SendFromQueue(queues, queues.Binary.Reader, Cost,
                    (socket, bytes) => SendInternal(socket, bytes, WebSocketMessageType.Binary)));
            }
            queues.Ready.TrySetResult(connection);
        }

        // Called with _stateGate held. A writer can notice a closed socket before
        // the receive loop does. Only the lifecycle owner may stop the watchdog.
        private void PauseSenders()
        {
            if (_queues is { } queues && queues.Ready.Task.IsCompleted)
                queues.Ready = NewReadySignal();
        }

        private void DiscardQueues()
        {
            var queues = _queues;
            _queues = null;
            if (queues == null)
                return;

            queues.Text.Writer.TryComplete();
            queues.Binary.Writer.TryComplete();
            queues.Ready.TrySetResult(null);
        }

        private async Task SendFromQueue<T>(SendQueues queues, ChannelReader<T> reader, Func<T, long> cost,
            Func<Connection, T, Task> send)
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var message))
                {
                    try
                    {
                        while (true)
                        {
                            var connection = await queues.Ready.Task.ConfigureAwait(false);
                            if (connection == null || queues != _queues)
                                return;
                            using (await connection.SendLock.LockAsync().ConfigureAwait(false))
                            {
                                if (connection != _connection || connection.Closing)
                                    continue;
                                if (connection.Socket?.State != WebSocketState.Open)
                                {
                                    lock (_stateGate)
                                    {
                                        if (connection == _connection)
                                            PauseSenders();
                                    }
                                    continue;
                                }
                                await send(connection, message).ConfigureAwait(false);
                                break;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, LogPrefix + "Failed to send queued message", Name);
                    }
                    finally
                    {
                        Interlocked.Add(ref queues.QueuedBytes, -cost(message));
                    }
                }
            }
        }

        private async Task SendInstantInternal(RequestMessage message)
        {
            var connection = _connection;
            if (connection?.Socket == null)
                return;
            using (await connection.SendLock.LockAsync().ConfigureAwait(false))
            {
                if (!connection.Closing)
                    await SendInternal(connection, message).ConfigureAwait(false);
            }
        }

        private async Task SendInstantInternal(ReadOnlyMemory<byte> message)
        {
            var connection = _connection;
            if (connection?.Socket == null)
                return;
            using (await connection.SendLock.LockAsync().ConfigureAwait(false))
            {
                if (!connection.Closing)
                    await SendInternal(connection, message, WebSocketMessageType.Binary).ConfigureAwait(false);
            }
        }

        private Task SendInternal(Connection connection, RequestMessage message) =>
            message.Text != null
                ? SendTextMessage(connection, message.Text)
                : SendInternal(connection, message.Bytes, WebSocketMessageType.Text);

        private async Task SendTextMessage(Connection connection, string text)
        {
            var encoding = GetEncoding();
            var byteCount = encoding.GetByteCount(text);
            var buffer = ArrayPool<byte>.Shared.Rent(byteCount);

            try
            {
                var written = encoding.GetBytes(text, 0, text.Length, buffer, 0);
                await SendInternal(connection, buffer.AsMemory(0, written), WebSocketMessageType.Text).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private Task SendInternal(Connection connection, ReadOnlySequence<byte> payload, WebSocketMessageType messageType)
        {
            if (payload.IsSingleSegment)
                return SendInternal(connection, payload.First, messageType);

            // One copy is cheaper than an async socket write per small segment.
            // Keep larger sequences streaming to avoid extra buffering and tail latency.
            const int coalesceLimit = 8 * 1024;
            return payload.Length <= coalesceLimit
                ? SendCoalesced(connection, payload, messageType)
                : SendSegments(connection, payload, messageType);
        }

        private async Task SendCoalesced(Connection connection, ReadOnlySequence<byte> payload, WebSocketMessageType messageType)
        {
            var length = (int)payload.Length;
            var bytes = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                payload.CopyTo(bytes.AsSpan(0, length));
                await SendInternal(connection, bytes.AsMemory(0, length), messageType).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }

        private async Task SendSegments(Connection connection, ReadOnlySequence<byte> payload, WebSocketMessageType messageType)
        {
            if (!CheckClientConnection(connection, payload.Length))
            {
                return;
            }

            var client = connection.Socket!;
            var cancellationToken = connection.Token;
            var segments = payload.GetEnumerator();
            // Only multi-segment payloads larger than the coalescing limit reach this path.
            segments.MoveNext();
            var current = segments.Current;
            while (segments.MoveNext())
            {
#if NETSTANDARD2_0
                await SendAsync(client, current, messageType, false, cancellationToken).ConfigureAwait(false);
#else
                await client
                    .SendAsync(current, messageType, false, cancellationToken)
                    .ConfigureAwait(false);
#endif

                current = segments.Current;
            }

#if NETSTANDARD2_0
            await SendAsync(client, current, messageType, true, cancellationToken).ConfigureAwait(false);
#else
            await client
                .SendAsync(current, messageType, true, cancellationToken)
                .ConfigureAwait(false);
#endif
        }

        private async Task SendInternal(Connection connection, ReadOnlyMemory<byte> payload, WebSocketMessageType messageType)
        {
            if (!CheckClientConnection(connection, payload.Length))
            {
                return;
            }

            var client = connection.Socket!;
            var cancellationToken = connection.Token;

#if NETSTANDARD2_0
            await SendAsync(client, payload, messageType, true, cancellationToken).ConfigureAwait(false);
#else
            await client
                .SendAsync(payload, messageType, true, cancellationToken)
                .ConfigureAwait(false);
#endif
        }

#if NETSTANDARD2_0
        private static Task SendAsync(WebSocket client, ReadOnlyMemory<byte> payload,
            WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (MemoryMarshal.TryGetArray(payload, out var segment))
            {
                return client.SendAsync(segment, messageType, endOfMessage, cancellationToken);
            }

            var buffer = payload.ToArray();
            return client.SendAsync(new ArraySegment<byte>(buffer), messageType, endOfMessage, cancellationToken);
        }
#endif

        private bool CheckClientConnection(Connection connection, long length)
        {
            if (connection.Socket?.State != WebSocketState.Open)
            {
                _logger.LogDebug(LogPrefix + "Client is not connected to server, cannot send binary, length: {length}", Name, length);
                return false;
            }

            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace(LogPrefix + "Sending binary, length: {length}", Name, length);
            }

            return true;
        }
    }
}
