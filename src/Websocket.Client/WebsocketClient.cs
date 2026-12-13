using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IO;
using System;
using System.IO;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Websocket.Client.Exceptions;
using Websocket.Client.Threading;

namespace Websocket.Client
{
    /// <summary>
    /// A simple websocket client with built-in reconnection and error handling
    /// </summary>
    public partial class WebsocketClient : IWebsocketClient
    {
        private readonly ILogger<WebsocketClient> _logger;
        private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connectionFactory;
        private readonly RecyclableMemoryStreamManager? _memoryStreamManager;
        private const string LogPrefix = "[WEBSOCKET {name}] ";
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
        private static readonly Lazy<RecyclableMemoryStreamManager> _globalMemoryStreamManager = new Lazy<RecyclableMemoryStreamManager>(() => new RecyclableMemoryStreamManager());

        private RecyclableMemoryStreamManager MemoryStreamManager =>
            _memoryStreamManager ?? _globalMemoryStreamManager.Value;

        private Uri _url;
        private readonly object _stateGate = new object();
        private volatile Connection? _connection;
        private volatile WebSocket? _client;
        private volatile bool _disposing;
        private volatile bool _isReconnectionEnabled = true;
        // One reference belongs to Dispose, plus one per notification in progress.
        private int _publishing = 1;
        private int _completed;
        private DisconnectionInfo? _exit;

        // A callback or continuation can act only on the attempt that created it.
        private sealed class Connection
        {
            public Connection(WebsocketAsyncLock session)
            {
                Session = session;
                Token = Lifetime.Token;
            }

            public readonly WebsocketAsyncLock Session;
            public readonly WebsocketAsyncLock SendLock = new WebsocketAsyncLock();
            public readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
            public readonly CancellationToken Token;
            public volatile WebSocket? Socket;
            public volatile bool Closing;
            public Timer? Timer;
            public long LastReceived;
        }

        private readonly Subject<ResponseMessage> _messageReceivedSubject = new Subject<ResponseMessage>();
        private readonly Subject<ReconnectionInfo> _reconnectionSubject = new Subject<ReconnectionInfo>();
        private readonly Subject<DisconnectionInfo> _disconnectedSubject = new Subject<DisconnectionInfo>();
        private readonly IObservable<ResponseMessage> _messageReceived;
        private readonly IObservable<ReconnectionInfo> _reconnectionHappened;
        private readonly IObservable<DisconnectionInfo> _disconnectionHappened;

        /// <summary>
        /// A simple websocket client with built-in reconnection and error handling
        /// </summary>
        /// <param name="url">Target websocket url (wss://)</param>
        /// <param name="clientFactory">Optional factory for native ClientWebSocket, use it whenever you need some custom features (proxy, settings, etc)</param>
        /// <param name="memoryStreamManager">Optional memory stream manager that can be reused on multiple occasions</param>
        public WebsocketClient(Uri url, Func<ClientWebSocket>? clientFactory = null, RecyclableMemoryStreamManager? memoryStreamManager = null)
            : this(url, null, GetClientFactory(clientFactory), memoryStreamManager)
        {
        }

        /// <summary>
        /// A simple websocket client with built-in reconnection and error handling
        /// </summary>
        /// <param name="url">Target websocket url (wss://)</param>
        /// <param name="logger">Logger instance, can be null</param>
        /// <param name="clientFactory">Optional factory for native ClientWebSocket, use it whenever you need some custom features (proxy, settings, etc)</param>
        /// <param name="memoryStreamManager">Optional memory stream manager that can be reused on multiple occasions</param>
        public WebsocketClient(Uri url, ILogger<WebsocketClient>? logger, Func<ClientWebSocket>? clientFactory = null, RecyclableMemoryStreamManager? memoryStreamManager = null)
            : this(url, logger, GetClientFactory(clientFactory), memoryStreamManager)
        {
        }

        /// <summary>
        /// A simple websocket client with built-in reconnection and error handling
        /// </summary>
        /// <param name="url">Target websocket url (wss://)</param>
        /// <param name="logger">Logger instance, can be null</param>
        /// <param name="connectionFactory">Optional factory for native creating and connecting to a websocket. The method should return a <see cref="WebSocket"/> which is connected. Use it whenever you need some custom features (proxy, settings, etc)</param>
        /// <param name="memoryStreamManager">Optional memory stream manager that can be reused on multiple occasions</param>
        public WebsocketClient(Uri url, ILogger<WebsocketClient>? logger, Func<Uri, CancellationToken, Task<WebSocket>>? connectionFactory, RecyclableMemoryStreamManager? memoryStreamManager = null)
        {
            Validations.Validations.ValidateInput(url, nameof(url));

            _logger = logger ?? NullLogger<WebsocketClient>.Instance;
            _url = url;
            _connectionFactory = connectionFactory ?? ((uri, token) => Connect(new ClientWebSocket(), uri, token));
            _memoryStreamManager = memoryStreamManager;
            _messageReceived = _messageReceivedSubject.AsObservable();
            _reconnectionHappened = _reconnectionSubject.AsObservable();
            // Isolate each observer. A throwing subscriber must not suppress a
            // later subscriber's CancelReconnection or interrupt recovery.
            _disconnectionHappened = Observable.Create<DisconnectionInfo>(observer =>
                _disconnectedSubject.Subscribe(
                    info => NotifySafely(() => observer.OnNext(info)),
                    observer.OnError,
                    () => NotifySafely(observer.OnCompleted)));
        }

        /// <summary>
        /// Remote server address. Reconnect after the change.
        /// </summary>
        public Uri Url
        {
            get => _url;
            set
            {
                Validations.Validations.ValidateInput(value, nameof(Url));
                _url = value;
            }
        }

        /// <summary>
        /// Stream with received message (raw format)
        /// </summary>
        public IObservable<ResponseMessage> MessageReceived => _messageReceived;

        /// <summary>
        /// Stream for reconnection event (triggered after the new connection) 
        /// </summary>
        public IObservable<ReconnectionInfo> ReconnectionHappened => _reconnectionHappened;

        /// <summary>
        /// Stream for disconnection event (triggered after the connection was lost) 
        /// </summary>
        public IObservable<DisconnectionInfo> DisconnectionHappened => _disconnectionHappened;

        /// <summary>
        /// Time range for how long to wait while connecting a new client.
        /// Default: 5 seconds
        /// </summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Time range for how long to wait before reconnecting if no message comes from server.
        /// Set null to disable this feature. 
        /// Default: 1 minute
        /// </summary>
        public TimeSpan? ReconnectTimeout { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Time range for how long to wait before reconnecting if last reconnection failed.
        /// Set null to disable this feature. 
        /// Default: 1 minute
        /// </summary>
        public TimeSpan? ErrorReconnectTimeout { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Time range for how long to wait before reconnecting if connection is lost with a transient error.
        /// Set null to disable this feature. 
        /// Default: null/disabled (immediately)
        /// </summary>
        public TimeSpan? LostReconnectTimeout { get; set; }

        /// <summary>
        /// Enable or disable reconnection functionality (enabled by default)
        /// </summary>
        public bool IsReconnectionEnabled
        {
            get => _isReconnectionEnabled;
            set
            {
                lock (_stateGate)
                {
                    _isReconnectionEnabled = value;
                    if (_connection is { Closing: false, Socket: not null } connection)
                        SetWatchdog(connection);
                }
            }
        }

        /// <summary>
        /// Get or set the name of the current websocket client instance.
        /// For logging purpose (in case you use more parallel websocket clients and want to distinguish between them)
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Returns true if Start() method was called at least once. False if not started or disposed
        /// </summary>
        public bool IsStarted => _connection != null;

        /// <summary>
        /// Returns true if client is running and connected to the server
        /// </summary>
        public bool IsRunning => _connection is { Closing: false, Socket.State: WebSocketState.Open };

        /// <summary>
        /// Enable or disable text message conversion from binary to string (via 'MessageEncoding' property).
        /// Default: true
        /// </summary>
        public bool IsTextMessageConversionEnabled { get; set; } = true;

        /// <inheritdoc />
        public bool IsInsideLock => _connection?.SendLock.IsLocked == true;

        /// <summary>
        /// Enable or disable automatic <see cref="MemoryStream.Dispose(bool)"/> of the <see cref="MemoryStream"/> 
        /// after sending data (only available for binary response).
        /// Setting value to false allows you to access the stream directly.
        /// <warning>However, keep in mind that you need to handle the dispose yourself.</warning>
        /// Default: true
        /// </summary>
        public bool IsStreamDisposedAutomatically { get; set; } = true;

        /// <inheritdoc />
        public Encoding? MessageEncoding { get; set; }

        /// <inheritdoc />
        public ClientWebSocket? NativeClient => GetSpecificOrThrow(_client);

        /// <summary>
        /// Terminate the websocket connection and cleanup everything
        /// </summary>
        public void Dispose()
        {
            Connection? connection;
            lock (_stateGate)
            {
                if (_disposing)
                    return;

                _disposing = true;
                connection = _connection;
                if (IsRunning)
                    _exit = DisconnectionInfo.Create(DisconnectionType.Exit, connection!.Socket, null);
                DetachConnection();
            }

            try
            {
                // Stop or reconnect owns any socket it already detached.
                if (connection != null)
                    Retire(connection);
            }
            finally
            {
                EndNotification();
            }
        }

        // Dispose can be called from inside a subscriber. Never wait for that callback
        // or complete a stream underneath its active OnNext.
        private void Publish<T>(Subject<T> subject, T value)
        {
            Interlocked.Increment(ref _publishing);
            try
            {
                if (!_disposing)
                    subject.OnNext(value);
            }
            finally
            {
                EndNotification();
            }
        }

        // A subscriber failure must not strand a pending reconnect, skip a close
        // handshake or prevent the remaining streams from completing.
        private void NotifySafely(Action notify)
        {
            try
            {
                notify();
            }
            catch (Exception e)
            {
                _logger.LogError(e, LogPrefix + "Lifecycle observer failed", Name);
            }
        }

        private void EndNotification()
        {
            if (Interlocked.Decrement(ref _publishing) != 0 || Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            NotifySafely(_messageReceivedSubject.OnCompleted);
            NotifySafely(_reconnectionSubject.OnCompleted);
            if (_exit != null)
                _disconnectedSubject.OnNext(_exit);
            _disconnectedSubject.OnCompleted();
        }

        /// <summary>
        /// Start listening to the websocket stream on the background thread.
        /// In case of connection error it doesn't throw an exception.
        /// Only streams a message via 'DisconnectionHappened' and logs it. 
        /// </summary>
        public Task Start()
        {
            return StartInternal(false);
        }

        /// <summary>
        /// Start listening to the websocket stream on the background thread. 
        /// In case of connection error it throws an exception.
        /// Fail fast approach. 
        /// </summary>
        public Task StartOrFail()
        {
            return StartInternal(true);
        }

        /// <summary>
        /// Stop/close websocket connection with custom close code.
        /// Method doesn't throw exception, only logs it and mark client as closed. 
        /// </summary>
        /// <returns>Returns true if close was initiated successfully</returns>
        public Task<bool> Stop(WebSocketCloseStatus status, string statusDescription)
        {
            return StopInternal(status, statusDescription, false);
        }

        /// <summary>
        /// Stop/close websocket connection with custom close code.
        /// Method could throw exceptions, but client is marked as closed anyway.
        /// </summary>
        /// <returns>Returns true if close was initiated successfully</returns>
        public Task<bool> StopOrFail(WebSocketCloseStatus status, string statusDescription)
        {
            return StopInternal(status, statusDescription, true);
        }

        private static Func<Uri, CancellationToken, Task<WebSocket>>? GetClientFactory(Func<ClientWebSocket>? clientFactory)
        {
            if (clientFactory == null)
                return null;

            return (uri, token) => Connect(clientFactory(), uri, token);
        }

        private static async Task<WebSocket> Connect(ClientWebSocket client, Uri uri, CancellationToken token)
        {
            try
            {
                await client.ConnectAsync(uri, token).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        private async Task StartInternal(bool failFast)
        {
            Connection connection;
            lock (_stateGate)
            {
                if (_disposing)
                    throw new WebsocketException($"Client {Name} is already disposed, starting not possible");
                if (_connection != null)
                    return;

                _connection = connection = new Connection(new WebsocketAsyncLock());
            }
            await StartClient(connection, ReconnectionType.Initial, failFast).ConfigureAwait(false);
        }

        // Called with _stateGate held. A late factory, reader or timer can no longer
        // change state once its connection is detached.
        private void DetachConnection(Connection? replacement = null)
        {
            if (_connection != null)
                BeginClose(_connection);
            _connection = replacement;
            if (replacement == null)
                DiscardQueues();
        }

        private void BeginClose(Connection connection)
        {
            lock (_stateGate)
            {
                if (_connection != connection || connection.Closing)
                    return;
                connection.Closing = true;
                connection.Timer?.Dispose();
                PauseSenders();
            }
        }

        private void Retire(Connection connection, bool abort = true)
        {
            try
            {
                connection.Lifetime.Cancel();
            }
            catch (Exception e)
            {
                _logger.LogError(e, LogPrefix + "Error canceling socket operations", Name);
            }
            finally
            {
                connection.Lifetime.Dispose();
            }

            try
            {
                if (abort)
                    connection.Socket?.Abort();
            }
            catch (Exception e)
            {
                _logger.LogError(e, LogPrefix + "Error aborting socket", Name);
            }
            finally
            {
                try
                {
                    connection.Socket?.Dispose();
                }
                catch (Exception e)
                {
                    _logger.LogError(e, LogPrefix + "Error disposing socket", Name);
                }
            }
        }

        private async Task<bool> StopInternal(WebSocketCloseStatus status, string description, bool failFast)
        {
            Connection? connection;
            lock (_stateGate)
            {
                if (_disposing)
                    throw new WebsocketException($"Client {Name} is already disposed, stopping not possible");

                connection = _connection;
                DetachConnection();
            }

            var socket = connection?.Socket;
            var closed = false;
            DisconnectionInfo info;
            try
            {
                if (socket?.State == WebSocketState.Open)
                {
                    // A close handshake can wait behind a stalled write. Bound both
                    // operations with the same lifetime so Stop can always retire it.
                    connection!.Lifetime.CancelAfter(CloseTimeout);
                    await socket.CloseAsync(status, description, connection.Token).ConfigureAwait(false);
                    closed = true;
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, LogPrefix + "Error while stopping client", Name);
                if (failFast)
                    throw new WebsocketException($"Failed to stop Websocket client {Name}, error: '{e.Message}'", e);
            }
            finally
            {
                // A failed close can still carry a status. Read it before disposal.
                try
                {
                    info = DisconnectionInfo.Create(DisconnectionType.ByUser, socket, null);
                }
                finally
                {
                    if (connection != null)
                        Retire(connection, abort: !closed);
                }
            }

            Publish(_disconnectedSubject, info);
            return closed;
        }

        private async Task StartClient(Connection connection, ReconnectionType type, bool failFast)
        {
            lock (_stateGate)
            {
                if (_connection != connection)
                    return;
                _queues ??= new SendQueues();
            }

            WebSocket socket;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                timeout.CancelAfter(ConnectTimeout);
                timeout.Token.ThrowIfCancellationRequested();
                socket = await _connectionFactory(_url, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                lock (_stateGate)
                {
                    if (_connection != connection)
                        return;
                    DiscardQueues();
                }

                var info = DisconnectionInfo.Create(DisconnectionType.Error, null, e);
                Publish(_disconnectedSubject, info);
                if (info.CancelReconnection)
                {
                    CancelReconnect(connection);
                    return;
                }
                if (_connection != connection)
                    return;
                if (failFast)
                    throw new WebsocketException($"Failed to start Websocket client {Name}, error: '{e.Message}'", e);

                _logger.LogError(e, LogPrefix + "Exception while connecting", Name);
                lock (_stateGate)
                {
                    if (_connection == connection && ErrorReconnectTimeout is TimeSpan delay)
                        connection.Timer = new Timer(RetryConnection, connection, delay, Timeout.InfiniteTimeSpan);
                }
                return;
            }

            // Reconnect already holds this lock. Serialize the initial notification
            // with later reconnects without locking a pending initial factory.
            using var initial = type == ReconnectionType.Initial
                ? await connection.Session.LockAsync().ConfigureAwait(false)
                : null;
            lock (_stateGate)
            {
                if (_connection == connection)
                {
                    _client = socket;
                    connection.LastReceived = DateTime.UtcNow.Ticks;
                    connection.Socket = socket;
                    SetWatchdog(connection);
                    StartSenders(connection);
                }
            }

            if (connection.Socket == null)
            {
                socket.Dispose();
                return;
            }

            if (_connection != connection)
                return;
            _ = Listen(connection);
            if (_connection != connection || connection.Closing)
                return;
            try
            {
                Publish(_reconnectionSubject, ReconnectionInfo.Create(type));
            }
            catch (Exception e)
            {
                // A failed observer does not invalidate a healthy socket.
                _logger.LogError(e, LogPrefix + "Reconnection handler failed", Name);
                if (_connection != connection)
                    return;
                var info = DisconnectionInfo.Create(DisconnectionType.Error, socket, e);
                Publish(_disconnectedSubject, info);
                if (failFast && !info.CancelReconnection)
                    throw new WebsocketException($"Reconnection handler failed for client {Name}", e);
            }
        }

        private async Task Listen(Connection connection)
        {
            var client = connection.Socket!;
            var token = connection.Token;
            Exception? error = null;
            DisconnectionInfo? serverClose = null;
            const int maxMessageBytes = 64 * 1024 * 1024;
            try
            {
                const int chunkSize = 1024 * 4;
                const int maxRetainedReceiveBufferSize = 1024 * 64;
                using var receiveBuffer = new PooledBufferWriter(chunkSize * 4);

                do
                {
                    try
                    {
#if NETSTANDARD2_0
                        WebSocketReceiveResult result;
#else
                        ValueWebSocketReceiveResult result;
#endif

                        while (true)
                        {
                            // At the limit allow an empty final continuation without growing the pool.
                            var remaining = maxMessageBytes - receiveBuffer.WrittenSegment.Count;
#if NETSTANDARD2_0
                            var buffer = remaining == 0 ? new ArraySegment<byte>(new byte[1]) :
                                receiveBuffer.GetSegment(Math.Min(chunkSize, remaining));
                            result = await client.ReceiveAsync(buffer, token).ConfigureAwait(false);
#else
                            var buffer = remaining == 0 ? new Memory<byte>(new byte[1]) :
                                receiveBuffer.GetMemory(Math.Min(chunkSize, remaining));
                            result = await client.ReceiveAsync(buffer, token).ConfigureAwait(false);
#endif

                            if (_connection != connection)
                                return;
                            if (result.Count > remaining)
                                throw new WebsocketException("Incoming WebSocket message exceeded 64 MiB.");

                            receiveBuffer.Advance(result.Count);

                            if (result.EndOfMessage)
                                break;
                        }

                        ResponseMessage message;

                        if (result.MessageType == WebSocketMessageType.Text && IsTextMessageConversionEnabled)
                        {
#if NETSTANDARD2_0
                            var segment = receiveBuffer.WrittenSegment;
                            var data = GetEncoding().GetString(segment.Array!, segment.Offset, segment.Count);
#else
                            var data = GetEncoding().GetString(receiveBuffer.WrittenSpan);
#endif
                            message = ResponseMessage.TextMessage(data);
                        }
                        else if (result.MessageType == WebSocketMessageType.Close)
                        {
                            BeginClose(connection);
                            serverClose = DisconnectionInfo.Create(DisconnectionType.ByServer, client, null);
                            Publish(_disconnectedSubject, serverClose);
                            if (_connection != connection)
                                return;

                            if (!serverClose.CancelClosing)
                            {
                                // A close reply can also queue behind a blocked write.
                                connection.Lifetime.CancelAfter(CloseTimeout);
                                await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", token)
                                    .ConfigureAwait(false);
                            }
                            break;
                        }
                        else
                        {
                            if (IsStreamDisposedAutomatically)
                            {
                                message = ResponseMessage.BinaryMessage(receiveBuffer.WrittenSpan.ToArray());
                            }
                            else
                            {
                                var stream = MemoryStreamManager.GetStream(receiveBuffer.WrittenSpan);
                                message = ResponseMessage.BinaryStreamMessage(stream);
                            }
                        }

                        if (_logger.IsEnabled(LogLevel.Trace))
                        {
                            _logger.LogTrace(LogPrefix + "Received:  {message}", Name, message);
                        }

                        Interlocked.Exchange(ref connection.LastReceived, DateTime.UtcNow.Ticks);
                        Publish(_messageReceivedSubject, message);
                    }
                    finally
                    {
                        receiveBuffer.Clear(maxRetainedReceiveBufferSize);
                    }

                } while (_connection == connection && client.State == WebSocketState.Open);
            }
            catch (Exception e)
            {
                if (_connection != connection)
                    return;
                _logger.LogError(e, LogPrefix + "Error while listening to websocket stream", Name);
                error = e;
            }

            if (_connection != connection)
                return;

            BeginClose(connection);
            var type = serverClose != null && !serverClose.CancelClosing
                ? ReconnectionType.ByServer
                : ReconnectionType.Lost;
            if (type == ReconnectionType.Lost && LostReconnectTimeout is TimeSpan delay && delay != TimeSpan.Zero)
            {
                lock (_stateGate)
                {
                    if (_connection != connection)
                        return;
                    DiscardQueues();
                }
                try
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
            }

            await ReconnectSynchronized(connection, type, false, error, serverClose).ConfigureAwait(false);
        }

        private Encoding GetEncoding()
        {
            if (MessageEncoding == null)
                MessageEncoding = Encoding.UTF8;
            return MessageEncoding;
        }

        private ClientWebSocket? GetSpecificOrThrow(WebSocket? client)
        {
            if (client == null)
                return null;
            var specific = client as ClientWebSocket;
            if (specific == null)
                throw new WebsocketException("Cannot cast 'WebSocket' client to 'ClientWebSocket', " +
                                             "provide correct type via factory or don't use this property at all.");
            return specific;
        }

        private DisconnectionType TranslateTypeToDisconnection(ReconnectionType type)
        {
            // beware enum indexes must correspond to each other
            return (DisconnectionType)type;
        }
    }
}
