using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Websocket.Client
{
    public partial class WebsocketClient
    {

        /// <summary>
        /// Force reconnection. 
        /// Closes current websocket stream and perform a new connection to the server.
        /// In case of connection error it doesn't throw an exception, but tries to reconnect indefinitely. 
        /// </summary>
        public Task Reconnect()
        {
            return ReconnectInternal(false);
        }

        /// <summary>
        /// Force reconnection. 
        /// Closes current websocket stream and perform a new connection to the server.
        /// In case of connection error it throws an exception and doesn't perform any other reconnection try. 
        /// </summary>
        public Task ReconnectOrFail()
        {
            return ReconnectInternal(true);
        }

        private Task ReconnectInternal(bool failFast)
        {
            var connection = _connection;
            return connection == null ? Task.CompletedTask :
                ReconnectSynchronized(connection, ReconnectionType.ByUser, failFast);
        }

        private async Task ReconnectSynchronized(Connection source, ReconnectionType type, bool failFast,
            Exception? error = null, DisconnectionInfo? serverClose = null)
        {
            // A send may be waiting for its own token to be canceled. Recovery must
            // never wait for the send lock before canceling and aborting that socket.
            using (await source.Session.LockAsync().ConfigureAwait(false))
            {
                Connection previous;
                Connection next;
                lock (_stateGate)
                {
                    var current = _connection;
                    if (current == null || current.Session != source.Session)
                        return;
                    if (type != ReconnectionType.ByUser && current != source)
                        return;
                    if (type == ReconnectionType.NoMessageReceived && !IsIdle(current))
                        return;

                    previous = current;
                    next = new Connection(previous.Session);
                    DetachConnection(next);
                }

                var info = serverClose ?? DisconnectionInfo.Create(TranslateTypeToDisconnection(type), previous.Socket, error);
                try
                {
                    if (type != ReconnectionType.Error && serverClose == null)
                        Publish(_disconnectedSubject, info);
                }
                finally
                {
                    Retire(previous);
                }

                if (_connection != next)
                    return;

                if (type != ReconnectionType.Error && (!IsReconnectionEnabled || info.CancelReconnection))
                {
                    CancelReconnect(next);
                    return;
                }

                await StartClient(next, type, failFast).ConfigureAwait(false);
            }
        }

        private void CancelReconnect(Connection connection)
        {
            lock (_stateGate)
            {
                if (_connection != connection)
                    return;
                DetachConnection();
            }
            Retire(connection);
        }

        private void RetryConnection(object? state)
        {
            _ = ReconnectSynchronized((Connection)state!, ReconnectionType.Error, false);
        }

        private void SetWatchdog(Connection connection)
        {
            connection.Timer?.Dispose();
            connection.Timer = IsReconnectionEnabled
                ? new Timer(LastChance, connection, 1000, 1000)
                : null;
        }

        private bool IsIdle(Connection connection)
        {
            return !connection.Closing && IsReconnectionEnabled && ReconnectTimeout is TimeSpan timeout &&
                   DateTime.UtcNow.Ticks - Interlocked.Read(ref connection.LastReceived) > timeout.Ticks;
        }

        private void LastChance(object? state)
        {
            var connection = (Connection)state!;
            if (_connection == connection && IsIdle(connection))
                _ = ReconnectSynchronized(connection, ReconnectionType.NoMessageReceived, false);
        }
    }
}
