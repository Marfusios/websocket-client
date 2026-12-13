#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Websocket.Client.Exceptions;
using Xunit;

namespace Websocket.Client.Tests;

public sealed class LifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task Stop_DuringPendingConnection_MustNotRestartClient()
    {
        var ready = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new ScriptedSocket();
        CancellationToken connectionToken = default;
        using var client = Create((_, token) =>
        {
            connectionToken = token;
            return ready.Task.WaitAsync(token);
        });
        var start = client.Start();

        await client.Stop(WebSocketCloseStatus.NormalClosure, "stop while connecting");
        var wasCanceledAtStop = connectionToken.IsCancellationRequested;
        ready.TrySetResult(socket);
        await start.WaitAsync(Deadline);

        Assert.False(client.IsStarted);
        Assert.False(client.IsRunning);
        Assert.True(wasCanceledAtStop);
    }

    [Fact]
    public async Task SynchronousInitialClose_MustNotBeReportedAsRunning()
    {
        var socket = new ScriptedSocket(ScriptedSocket.FirstReceive.Close);
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        client.IsReconnectionEnabled = false;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var disconnected = client.DisconnectionHappened.Subscribe(x =>
        {
            if (x.Type == DisconnectionType.ByServer) closed.TrySetResult(true);
        });

        await client.StartOrFail();
        await closed.Task.WaitAsync(Deadline);
        var stopped = await BecomesTrueWithin(() => !client.IsRunning && !client.IsStarted, Deadline);

        Assert.True(stopped, "The close event was observed, but the client still reports running/started.");
        Assert.False(client.IsRunning);
        Assert.False(client.IsStarted);
    }

    [Fact]
    public async Task SynchronousReceiveDuringReconnect_MustNotLoseFailure()
    {
        var first = new ScriptedSocket();
        var second = new ScriptedSocket(ScriptedSocket.FirstReceive.Fail);
        var attempts = 0;
        using var client = Create((_, _) =>
            Task.FromResult<WebSocket>(Interlocked.Increment(ref attempts) == 1 ? first : second));
        var lost = 0;
        var lostEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var disconnected = client.DisconnectionHappened.Subscribe(x =>
        {
            if (x.Type == DisconnectionType.Lost)
            {
                Interlocked.Increment(ref lost);
                x.CancelReconnection = true;
                lostEvent.TrySetResult(true);
            }
        });
        await client.StartOrFail();

        await client.ReconnectOrFail();

        Assert.True(await CompletesWithin(lostEvent.Task, Deadline),
            "The replacement socket failed to receive, but no Lost notification arrived.");
        Assert.True(await BecomesTrueWithin(() => !client.IsRunning, Deadline));
        Assert.Equal(1, Volatile.Read(ref lost));
        Assert.False(client.IsRunning);
    }

    [Fact]
    public async Task SynchronousInitialMessage_MustObserveRunningState()
    {
        var socket = new ScriptedSocket(ScriptedSocket.FirstReceive.Text);
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        var runningWhenReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var received = client.MessageReceived.Subscribe(_ =>
        {
            runningWhenReceived.TrySetResult(client.IsRunning);
        });

        await client.StartOrFail();

        Assert.True(await runningWhenReceived.Task.WaitAsync(Deadline));
    }

    [Fact]
    public async Task SuccessfulManualRecovery_MustCancelPreviousErrorTimer()
    {
        var thirdAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var client = Create((_, _) =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1) throw new InvalidOperationException("initial failure");
            if (attempt >= 3) thirdAttempt.TrySetResult(true);
            return Task.FromResult<WebSocket>(new ScriptedSocket());
        });
        client.ErrorReconnectTimeout = TimeSpan.FromMilliseconds(250);
        await client.Start();

        await client.ReconnectOrFail();
        var timerReconnected = await CompletesWithin(thirdAttempt.Task, TimeSpan.FromMilliseconds(750));

        Assert.False(timerReconnected);
        Assert.Equal(2, Volatile.Read(ref attempts));
    }

    [Fact]
    public async Task ServerClose_CancelReconnection_MustPreventAnotherConnection()
    {
        var socket = new ScriptedSocket();
        var attempted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var client = Create((_, _) =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                attempted.TrySetResult(true);
                return Task.FromResult<WebSocket>(new ScriptedSocket());
            }
            return Task.FromResult<WebSocket>(socket);
        });
        using var disconnected = client.DisconnectionHappened.Subscribe(x =>
        {
            if (x.Type == DisconnectionType.ByServer) x.CancelReconnection = true;
        });
        await client.StartOrFail();

        socket.ReceiveServerClose();
        var reconnected = await CompletesWithin(attempted.Task, TimeSpan.FromMilliseconds(500));

        Assert.False(reconnected);
        Assert.False(client.IsStarted);
        Assert.False(client.Send("after canceled reconnect"));
    }

    private static WebsocketClient Create(Func<Uri, CancellationToken, Task<WebSocket>> factory) =>
        new(new Uri("ws://lifecycle.invalid"), null, factory)
        {
            ReconnectTimeout = null,
            ErrorReconnectTimeout = null,
            LostReconnectTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };

    private static async Task<bool> CompletesWithin(Task task, TimeSpan deadline)
    {
        using var timeout = new CancellationTokenSource();
        var delay = Task.Delay(deadline, timeout.Token);
        var winner = await Task.WhenAny(task, delay);
        timeout.Cancel();
        if (winner != task) return false;
        await task;
        return true;
    }

    private static async Task<bool> BecomesTrueWithin(Func<bool> condition, TimeSpan deadline)
    {
        using var timeout = new CancellationTokenSource(deadline);
        while (!condition())
        {
            try { await Task.Delay(5, timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return condition(); }
        }
        return true;
    }

    [Fact]
    public async Task Reconnect_CancelsBlockedSendBeforeReplacingTheSocket()
    {
        using var first = new ScriptedSocket { BlockSends = true };
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        var send = client.SendInstant("held");
        await first.Sending.Task.WaitAsync(Deadline);
        await client.ReconnectOrFail().WaitAsync(Deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(Deadline));
        await client.SendInstant("new").WaitAsync(Deadline);
        Assert.Equal(1, second.Sent);
    }

    [Fact]
    public async Task Reconnect_AfterFailedStartOrFail_StartsBothQueueReaders()
    {
        using var socket = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => ++calls == 1
            ? Task.FromException<WebSocket>(new InvalidOperationException("initial failure"))
            : Task.FromResult<WebSocket>(socket));
        await Assert.ThrowsAsync<WebsocketException>(client.StartOrFail);
        await client.ReconnectOrFail();
        await AssertBothQueuesDeliver(client, socket);
    }

    [Fact]
    public async Task StopThenStart_KeepsOneActiveReaderPerQueue()
    {
        using var first = new ScriptedSocket();
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        await AssertBothQueuesDeliver(client, first);
        await client.StopOrFail(WebSocketCloseStatus.NormalClosure, "restart");
        await client.StartOrFail();
        await AssertBothQueuesDeliver(client, second);
    }

    private static async Task AssertBothQueuesDeliver(WebsocketClient client, ScriptedSocket socket)
    {
        Assert.True(client.Send("queued"));
        Assert.True(client.Send(new byte[] { 1 }));
        Assert.True(await BecomesTrueWithin(() => socket.Sent == 2, Deadline));
        Assert.True(client.TextSenderRunning && client.BinarySenderRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_CompletesAfterMessageCallbackReturns(bool reentrant)
    {
        using var client = new WebsocketClient(new Uri("ws://lifecycle.invalid"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var events = new ConcurrentQueue<string>();
        using var sub = client.MessageReceived.Subscribe(_ =>
        {
            events.Enqueue("start");
            entered.SetResult();
            if (reentrant) client.Dispose();
            else Assert.True(release.Wait(Deadline));
            events.Enqueue("end");
        }, () => events.Enqueue("completed"));

        var delivery = Task.Run(() => client.StreamFakeMessage(ResponseMessage.TextMessage("test")));
        await entered.Task.WaitAsync(Deadline);
        if (!reentrant) client.Dispose();
        release.Set();
        await delivery.WaitAsync(Deadline);
        Assert.Equal(new[] { "start", "end", "completed" }, events);
    }

    [Fact]
    public void DisposeBeforeStart_ReleasesQueuedPayloads()
    {
        using var client = new WebsocketClient(new Uri("ws://lifecycle.invalid"));
        var payload = Enqueue(client);
        client.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(payload.IsAlive);
        GC.KeepAlive(client);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference Enqueue(WebsocketClient c)
        {
            var bytes = new byte[1024 * 1024];
            Assert.True(c.Send(bytes));
            Assert.True(c.SendAsText(bytes));
            return new WeakReference(bytes);
        }
    }

    [Fact]
    public async Task Queues_ShareBudgetAndReleaseItAfterDelivery()
    {
        using var socket = new ScriptedSocket();
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        var payload = new byte[1024 * 1024];
        for (var i = 0; i < 32; ++i)
        {
            Assert.True(client.Send(payload));
            Assert.True(client.SendAsText(payload));
        }
        Assert.False(client.Send("too much"));
        Assert.False(client.Send(Array.Empty<byte>()));
        await client.StartOrFail();
        Assert.True(await BecomesTrueWithin(() => socket.Sent == 64, Deadline));
        Assert.True(client.Send("fits again"));
        Assert.True(await BecomesTrueWithin(() => socket.Sent == 65, Deadline));
    }

    [Fact]
    public async Task ReceiveLimit_AllowsAnEmptyFinalContinuation()
    {
        using var socket = new ScriptedSocket { MessageBytes = 64 * 1024 * 1024 };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        var sizes = new ConcurrentQueue<int>();
        using var received = client.MessageReceived.Subscribe(message => sizes.Enqueue(message.Binary!.Length));
        await client.StartOrFail();
        Assert.Equal(64 * 1024 * 1024, Assert.Single(sizes));
        Assert.True(client.IsRunning);
    }

    [Fact]
    public async Task UnfinishedMessage_StopsAtReceiveLimit()
    {
        using var socket = new ScriptedSocket { MessageBytes = int.MaxValue };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        client.IsReconnectionEnabled = false;
        DisconnectionInfo? lost = null;
        using var subscription = client.DisconnectionHappened.Subscribe(x => lost = x);
        await client.StartOrFail();
        Assert.True(await BecomesTrueWithin(() => !client.IsStarted, Deadline));
        Assert.Equal(64 * 1024 * 1024 + 1, socket.BytesRead);
        Assert.Equal(DisconnectionType.Lost, lost?.Type);
        Assert.IsType<WebsocketException>(lost!.Exception);
    }

    [Fact]
    public async Task ServerClose_DoesNotDropMessagesQueuedDuringClose()
    {
        using var first = new ScriptedSocket { HoldClose = true };
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        first.ReceiveServerClose();
        await first.Closing.Task.WaitAsync(Deadline);
        Assert.True(client.Send("next"));
        await Task.Delay(50);
        first.ResumeClose.TrySetResult();
        await second.Sending.Task.WaitAsync(Deadline);
        Assert.Equal(0, first.Sent);
        Assert.Equal(1, second.Sent);
    }

    [Fact]
    public async Task StoppedAttempt_CannotReplaceNewerConnectionEvenIfFactoryIgnoresCancellation()
    {
        using var obsolete = new ScriptedSocket();
        using var active = new ScriptedSocket();
        var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = Create((_, _) => ++calls == 1 ? pending.Task : Task.FromResult<WebSocket>(active));
        var start = client.StartOrFail();
        await client.Stop(WebSocketCloseStatus.NormalClosure, "stop");
        await client.StartOrFail();
        pending.SetResult(obsolete);
        await start.WaitAsync(Deadline);
        Assert.Equal(WebSocketState.Closed, obsolete.State);
        await client.SendInstant("current").WaitAsync(Deadline);
        Assert.Equal(1, active.Sent);
    }

    [Fact]
    public async Task Restart_DoesNotWaitForAnObsoleteReconnectFactory()
    {
        using var obsolete = new ScriptedSocket();
        var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = Create((_, _) => ++calls == 2 ? pending.Task : Task.FromResult<WebSocket>(new ScriptedSocket()));
        await client.StartOrFail();
        var reconnect = client.ReconnectOrFail();
        await client.Stop(WebSocketCloseStatus.NormalClosure, "restart");
        try
        {
            await client.StartOrFail();
            await client.ReconnectOrFail().WaitAsync(Deadline);
            Assert.Equal(4, calls);
        }
        finally
        {
            pending.TrySetResult(obsolete);
            await reconnect.WaitAsync(Deadline);
        }
        Assert.Equal(WebSocketState.Closed, obsolete.State);
        Assert.True(client.IsRunning);
    }

    [Fact]
    public async Task FailedStart_DiscardsPreStartAndPendingSendsBeforeRecovery()
    {
        using var socket = new ScriptedSocket();
        var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var client = Create((_, _) => ++attempts == 1 ? pending.Task : Task.FromResult<WebSocket>(socket));
        Assert.True(client.Send("old"));
        var start = client.Start();
        Assert.True(client.Send(new byte[] { 1 }));
        pending.SetException(new WebSocketException("offline"));
        await start.WaitAsync(Deadline);

        var accepted = client.Send("offline");
        await client.ReconnectOrFail();
        await AssertOnlyFreshMessages(client, socket);
        Assert.False(accepted);
    }

    [Fact]
    public async Task Stop_DiscardsBothQueuesEvenWhenAWriteIsBlocked()
    {
        using var first = new ScriptedSocket { BlockSends = true };
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        Assert.True(client.Send("blocked"));
        await first.Sending.Task.WaitAsync(Deadline);
        Assert.True(client.Send("stale"));
        Assert.True(client.Send(new byte[] { 1 }));
        await client.StopOrFail(WebSocketCloseStatus.NormalClosure, "restart");
        await client.StartOrFail();
        await AssertOnlyFreshMessages(client, second);
    }

    [Fact]
    public async Task StoppedClient_RejectsSendsUntilNextStart()
    {
        using var first = new ScriptedSocket();
        using var second = new ScriptedSocket();
        var attempts = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++attempts == 1 ? first : second));
        await client.StartOrFail();
        await client.StopOrFail(WebSocketCloseStatus.NormalClosure, "restart");
        var accepted = new[] { client.Send("old"), client.Send(new byte[] { 1 }), client.SendAsText(new byte[] { 2 }) };
        await client.StartOrFail();
        await AssertOnlyFreshMessages(client, second);
        Assert.All(accepted, Assert.False);
    }

    [Fact]
    public async Task FailedRetries_DoNotReplayHeartbeatsBeforeAuthentication()
    {
        using var first = new ScriptedSocket(ScriptedSocket.FirstReceive.Fail);
        using var last = new ScriptedSocket();
        var attempts = 0;
        using var client = Create((_, _) => ++attempts switch
        {
            1 => Task.FromResult<WebSocket>(first),
            <= 6 => Task.FromException<WebSocket>(new WebSocketException("offline")),
            _ => Task.FromResult<WebSocket>(last)
        });
        var accepted = 0;
        using var errors = client.DisconnectionHappened.Subscribe(info =>
        {
            if (info.Type == DisconnectionType.Error && client.Send("ping"))
                Interlocked.Increment(ref accepted);
        });
        using var auth = client.ReconnectionHappened.Subscribe(info =>
        {
            if (info.Type == ReconnectionType.Error) client.Send("AUTH");
        });
        client.ErrorReconnectTimeout = TimeSpan.FromMilliseconds(20);
        await client.StartOrFail();

        await last.Sending.Task.WaitAsync(Deadline);
        Assert.Equal((byte)'A', last.FirstBytes.First());
        Assert.Equal(0, accepted);
        Assert.Equal(7, attempts);
    }

    [Fact]
    public async Task LostConnection_RejectsQueuedSendsDuringRetryDelay()
    {
        using var first = new ScriptedSocket(ScriptedSocket.FirstReceive.Fail);
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        client.LostReconnectTimeout = TimeSpan.FromMinutes(1);
        await client.StartOrFail();
        Assert.False(client.IsRunning);
        Assert.False(client.Send("stale"));
        await client.ReconnectOrFail();
        await AssertOnlyFreshMessages(client, second);
    }

    [Fact]
    public async Task SuccessfulRetry_DeliversMessagesQueuedWhileConnecting()
    {
        using var socket = new ScriptedSocket();
        var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = Create((_, _) => ++calls == 1
            ? Task.FromException<WebSocket>(new WebSocketException("offline"))
            : pending.Task);
        await client.Start();
        var retry = client.ReconnectOrFail();
        Assert.True(client.Send("pending"));
        pending.SetResult(socket);
        await retry.WaitAsync(Deadline);
        await socket.Sending.Task.WaitAsync(Deadline);
        Assert.Equal((byte)'p', Assert.Single(socket.FirstBytes));
    }

    private static async Task AssertOnlyFreshMessages(WebsocketClient client, ScriptedSocket socket)
    {
        // The markers follow every earlier item on their respective FIFO queue.
        Assert.True(client.Send("AUTH"));
        Assert.True(client.Send(new byte[] { (byte)'B' }));
        Assert.True(await BecomesTrueWithin(() =>
            socket.FirstBytes.Contains((byte)'A') && socket.FirstBytes.Contains((byte)'B'), Deadline));
        Assert.Equal(new byte[] { (byte)'A', (byte)'B' }, socket.FirstBytes.OrderBy(b => b));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThrowingReconnectionHandler_ReportsErrorAndKeepsListening(bool failFast)
    {
        using var socket = new ScriptedSocket(ScriptedSocket.FirstReceive.Text);
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        var error = new InvalidOperationException("handler");
        DisconnectionInfo? reported = null;
        string? text = null;
        using var received = client.MessageReceived.Subscribe(message => text = message.Text);
        using var disconnected = client.DisconnectionHappened.Subscribe(info => reported = info);
        using var reconnected = client.ReconnectionHappened.Subscribe(_ => throw error);

        if (failFast)
            Assert.Same(error, (await Assert.ThrowsAsync<WebsocketException>(client.StartOrFail)).InnerException);
        else
            await client.Start();

        Assert.Equal(DisconnectionType.Error, reported?.Type);
        Assert.Same(error, reported!.Exception);
        Assert.Equal("x", text);
        Assert.True(client.IsRunning);
    }

    [Fact]
    public async Task ReconnectionHandler_CanReceiveWhileItIsRunning()
    {
        using var socket = new ScriptedSocket();
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        var listening = false;
        using var reconnected = client.ReconnectionHappened.Subscribe(_ => listening = socket.IsListening);
        await client.StartOrFail();
        Assert.True(listening);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_CapturesCloseStatusBeforeRetiringTheSocket(bool failClose)
    {
        var socket = new ScriptedSocket { RejectDisposedReads = true, FailClose = failClose };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        DisconnectionInfo? closed = null;
        using var subscription = client.DisconnectionHappened.Subscribe(info => closed = info);
        await client.StartOrFail();

        Assert.Equal(!failClose, await client.Stop(WebSocketCloseStatus.NormalClosure, "done"));
        Assert.Equal(DisconnectionType.ByUser, closed?.Type);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, closed?.CloseStatus);
        Assert.Equal(1, socket.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_OwnsSocketDisposalEvenIfClientIsDisposed(bool duringClose)
    {
        var socket = new ScriptedSocket { HoldClose = duringClose };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        await client.StartOrFail();

        var stop = client.StopOrFail(WebSocketCloseStatus.NormalClosure, "done");
        await socket.Closing.Task.WaitAsync(Deadline);
        if (duringClose) client.Dispose();
        var disposalsBeforeRelease = socket.DisposeCount;
        socket.ResumeClose.TrySetResult();
        Assert.True(await stop.WaitAsync(Deadline));
        client.Dispose();

        if (duringClose) Assert.Equal(0, disposalsBeforeRelease);
        Assert.Equal(1, socket.DisposeCount);
    }

    [Fact]
    public async Task Reconnect_FromInitialNotification_WaitsForAllInitialObservers()
    {
        using var client = Create((_, _) => Task.FromResult<WebSocket>(new ScriptedSocket()));
        Task? reconnect = null;
        var seen = new ConcurrentQueue<ReconnectionType>();
        using var first = client.ReconnectionHappened.Subscribe(info =>
        {
            if (info.Type == ReconnectionType.Initial) reconnect = client.ReconnectOrFail();
        });
        using var second = client.ReconnectionHappened.Subscribe(info => seen.Enqueue(info.Type));

        await client.StartOrFail();
        await reconnect!.WaitAsync(Deadline);

        Assert.Equal(new[] { ReconnectionType.Initial, ReconnectionType.ByUser }, seen);
    }

    [Fact]
    public async Task InitialFactory_CanBeReplacedBeforeItReturns()
    {
        var pending = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var obsolete = new ScriptedSocket();
        var current = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => ++calls == 1 ? pending.Task : Task.FromResult<WebSocket>(current));
        var start = client.StartOrFail();
        try
        {
            await client.ReconnectOrFail().WaitAsync(Deadline);
        }
        finally
        {
            pending.TrySetResult(obsolete);
            await start.WaitAsync(Deadline);
        }
        Assert.Equal(1, obsolete.DisposeCount);
        Assert.True(current.IsListening);
    }

    [Fact]
    public async Task ThrowingInitialObserver_AfterDispose_DoesNotReadRetiredSocket()
    {
        var socket = new ScriptedSocket { RejectDisposedReads = true };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        using var observer = client.ReconnectionHappened.Subscribe(_ =>
        {
            client.Dispose();
            throw new InvalidOperationException("after disposal");
        });

        await client.Start();
        Assert.Equal(1, socket.DisposeCount);
    }

    [Fact]
    public async Task CancelFailedConnection_AllowsFreshStart()
    {
        var calls = 0;
        using var client = Create((_, _) => ++calls == 1
            ? Task.FromException<WebSocket>(new WebSocketException("offline"))
            : Task.FromResult<WebSocket>(new ScriptedSocket()));
        using var cancel = client.DisconnectionHappened.Subscribe(info => info.CancelReconnection = true);

        await client.Start();
        Assert.False(client.IsStarted);
        Assert.False(client.Send("stale"));
        await client.StartOrFail();
        Assert.True(client.IsRunning);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Stop_CancelsBlockedSendWhenCloseCannotProgress()
    {
        using var socket = new ScriptedSocket { BlockSends = true, BlockClose = true };
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        await client.StartOrFail();
        var pending = client.SendInstant("stuck");
        await socket.Sending.Task.WaitAsync(Deadline);
        var stop = client.Stop(WebSocketCloseStatus.NormalClosure, "stop");
        Assert.False(await stop.WaitAsync(TimeSpan.FromSeconds(8)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
        Assert.False(client.IsStarted);
        Assert.False(client.IsRunning);
    }

    [Fact]
    public async Task ServerClose_CancelsBlockedWriteAndResumesQueuedSends()
    {
        using var first = new ScriptedSocket { BlockSends = true, BlockClose = true };
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        var pending = client.SendInstant("stuck");
        await first.Sending.Task.WaitAsync(Deadline);

        first.ReceiveServerClose();
        await first.Closing.Task.WaitAsync(Deadline);
        Assert.True(client.Send("next"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(8)));
        await second.Sending.Task.WaitAsync(Deadline);
        Assert.Equal(2, calls);
        Assert.Equal((byte)'n', Assert.Single(second.FirstBytes));
    }

    [Fact]
    public async Task WaitingInstantSend_CannotSwitchToReplacementSocket()
    {
        using var first = new ScriptedSocket { HoldSend = true };
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        var held = client.SendInstant("first");
        await first.Sending.Task.WaitAsync(Deadline);
        var waitingText = client.SendInstant("stale");
        var waitingBytes = client.SendInstant(new byte[] { 1 });
        await client.ReconnectOrFail().WaitAsync(Deadline);
        first.ResumeSend.TrySetResult();
        await Task.WhenAll(held, waitingText, waitingBytes).WaitAsync(Deadline);
        Assert.Equal(0, second.Sent);
    }

    [Theory]
    [InlineData(DisconnectionType.Lost)]
    [InlineData(DisconnectionType.NoMessageReceived)]
    [InlineData(DisconnectionType.Error)]
    [InlineData(DisconnectionType.ByUser)]
    [InlineData(DisconnectionType.ByServer)]
    public async Task ThrowingDisconnectionHandler_CannotStrandReconnect(DisconnectionType reason)
    {
        using var first = new ScriptedSocket(reason == DisconnectionType.Lost
            ? ScriptedSocket.FirstReceive.Fail : ScriptedSocket.FirstReceive.Wait);
        using var second = new ScriptedSocket();
        int calls = 0, failures = 0;
        using var client = Create((_, _) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return Task.FromResult<WebSocket>(second);
            if (reason == DisconnectionType.Error) throw new WebSocketException("offline");
            return Task.FromResult<WebSocket>(first);
        });
        if (reason == DisconnectionType.NoMessageReceived) client.ReconnectTimeout = TimeSpan.Zero;
        client.ErrorReconnectTimeout = TimeSpan.FromMilliseconds(20);
        using var handler = client.DisconnectionHappened.Subscribe(info =>
        {
            if (info.Type != reason) return;
            client.ReconnectTimeout = null;
            Interlocked.Increment(ref failures);
            throw new InvalidOperationException("subscriber failed");
        });
        var recovered = new TaskCompletionSource<ReconnectionType>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connected = client.ReconnectionHappened.Subscribe(info =>
        {
            if (info.Type != ReconnectionType.Initial) recovered.TrySetResult(info.Type);
        });

        await client.Start();
        if (reason == DisconnectionType.ByUser) await client.ReconnectOrFail();
        if (reason == DisconnectionType.ByServer) first.ReceiveServerClose();

        Assert.Equal((ReconnectionType)reason, await recovered.Task.WaitAsync(Deadline));
        Assert.Equal(1, failures);
        Assert.Equal(2, calls);
        Assert.True(client.IsRunning);
        if (reason == DisconnectionType.ByServer) Assert.True(first.Closing.Task.IsCompleted);
        await AssertOnlyFreshMessages(client, second);
    }

    [Fact]
    public async Task ThrowingDisconnectionHandler_LaterSubscriberCanStillCancelReconnect()
    {
        using var socket = new ScriptedSocket();
        int calls = 0;
        using var client = Create((_, _) =>
        {
            ++calls;
            return Task.FromResult<WebSocket>(socket);
        });
        using var broken = client.DisconnectionHappened.Subscribe(_ => throw new InvalidOperationException());
        using var cancel = client.DisconnectionHappened.Subscribe(info => info.CancelReconnection = true);
        await client.StartOrFail();
        await client.ReconnectOrFail();
        Assert.False(client.IsStarted);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ThrowingDisconnectionHandler_PreservesCancellationDecision()
    {
        using var socket = new ScriptedSocket(ScriptedSocket.FirstReceive.Fail);
        int calls = 0;
        using var client = Create((_, _) =>
        {
            ++calls;
            return Task.FromResult<WebSocket>(socket);
        });
        using var handler = client.DisconnectionHappened.Subscribe(info =>
        {
            info.CancelReconnection = true;
            throw new InvalidOperationException("after cancellation");
        });
        await client.StartOrFail();
        Assert.True(await BecomesTrueWithin(() => !client.IsStarted, Deadline));
        Assert.False(client.Send("offline"));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrowingDisconnectionHandler_DoesNotInterruptShutdown(bool dispose)
    {
        using var socket = new ScriptedSocket();
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        DisconnectionType? reason = null;
        bool completed = false;
        using var handler = client.DisconnectionHappened.Subscribe(info =>
        {
            reason = info.Type;
            throw new InvalidOperationException("during shutdown");
        });
        // Rx detaches observers that throw. Verify completion on an independent subscription.
        using var observer = client.DisconnectionHappened.Subscribe(_ => { }, () => completed = true);
        await client.StartOrFail();
        if (dispose) client.Dispose();
        else Assert.True(await client.Stop(WebSocketCloseStatus.NormalClosure, "stop"));
        Assert.Equal(dispose ? DisconnectionType.Exit : DisconnectionType.ByUser, reason);
        Assert.Equal(dispose, completed);
        Assert.False(client.IsStarted);
    }

    [Fact]
    public void ThrowingCompletionHandler_DoesNotPreventOtherStreamsFromCompleting()
    {
        using var client = new WebsocketClient(new Uri("ws://lifecycle.invalid"));
        int completed = 0;
        using var messages = client.MessageReceived.Subscribe(_ => { }, () => throw new InvalidOperationException());
        using var connected = client.ReconnectionHappened.Subscribe(_ => { }, () => ++completed);
        using var disconnected = client.DisconnectionHappened.Subscribe(_ => { }, () => ++completed);
        client.Dispose();
        Assert.Equal(2, completed);
    }

    [Fact]
    public async Task NonOpenSocketSeenBySender_WatchdogRecoversWhileReceiveIsPending()
    {
        using var first = new ScriptedSocket();
        using var second = new ScriptedSocket();
        var calls = 0;
        using var client = Create((_, _) => Task.FromResult<WebSocket>(++calls == 1 ? first : second));
        await client.StartOrFail();
        first.MarkAbortedWithoutEndingReceive();
        Assert.True(client.Send("queued"));
        await first.AbortedStateRead.Task.WaitAsync(Deadline);
        client.ReconnectTimeout = TimeSpan.Zero;
        await second.Sending.Task.WaitAsync(Deadline);
        client.ReconnectTimeout = null;
        Assert.Equal(0, first.Sent);
        Assert.Equal(1, second.Sent);
        Assert.True(client.IsRunning);
    }

    [Fact]
    public async Task StopBeforeFirstStart_DiscardsPreStartMessages()
    {
        using var socket = new ScriptedSocket();
        using var client = Create((_, _) => Task.FromResult<WebSocket>(socket));
        Assert.True(client.Send("old"));
        Assert.False(await client.Stop(WebSocketCloseStatus.NormalClosure, "discard"));
        Assert.False(client.Send("stopped"));
        await client.StartOrFail();
        await AssertOnlyFreshMessages(client, socket);
    }

    private sealed class ScriptedSocket : WebSocket
    {
        public enum FirstReceive { Wait, Text, Close, Fail }
        private readonly FirstReceive _firstReceive;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly TaskCompletionSource<bool> _close = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MessageBytes { get; init; }
        private bool _endSent;
        public int BytesRead { get; private set; }
        public bool IsListening => Volatile.Read(ref _receives) != 0;
        private int _receives;
        private int _disposed;
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        public ScriptedSocket(FirstReceive firstReceive = FirstReceive.Wait) => _firstReceive = firstReceive;
        public int DisposeCount => Volatile.Read(ref _disposed);
        public bool RejectDisposedReads { get; init; }
        public override WebSocketCloseStatus? CloseStatus => RejectDisposedReads && DisposeCount != 0
            ? throw new ObjectDisposedException(nameof(ScriptedSocket)) : _closeStatus;
        public override string? CloseStatusDescription => _closeStatus.HasValue ? "audit close" : null;
        public TaskCompletionSource AbortedStateRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void MarkAbortedWithoutEndingReceive() => _state = WebSocketState.Aborted;
        public override WebSocketState State
        {
            get
            {
                if (_state == WebSocketState.Aborted) AbortedStateRead.TrySetResult();
                return _state;
            }
        }
        public override string? SubProtocol => null;
        public void ReceiveServerClose() => _close.TrySetResult(true);
        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            if (Volatile.Read(ref _disposed) == 0) _shutdown.Cancel();
        }
        public override void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) != 1) return;
            _state = WebSocketState.Closed;
            _shutdown.Cancel();
            _shutdown.Dispose();
        }
        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken token)
        {
            Closing.TrySetResult();
            if (HoldClose) await ResumeClose.Task.WaitAsync(token);
            if (BlockClose) await Task.Delay(Timeout.Infinite, token);
            _closeStatus = closeStatus;
            if (FailClose) throw new WebSocketException("close failed after receiving status");
            _state = WebSocketState.Closed;
            if (Volatile.Read(ref _disposed) == 0) _shutdown.Cancel();
        }
        public bool HoldClose { get; init; }
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeClose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            CloseAsync(status, description, token);

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            var result = await ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            return new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
        }
        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (MessageBytes > 0 && !_endSent)
            {
                var count = Math.Min(MessageBytes - BytesRead, buffer.Length);
                buffer.Span.Slice(0, count).Clear();
                BytesRead += count;
                _endSent = count == 0;
                return ValueTask.FromResult(new ValueWebSocketReceiveResult(count, WebSocketMessageType.Binary, _endSent));
            }
            if (Interlocked.Increment(ref _receives) == 1)
            {
                switch (_firstReceive)
                {
                    case FirstReceive.Text:
                        buffer.Span[0] = (byte)'x';
                        return ValueTask.FromResult(new ValueWebSocketReceiveResult(1, WebSocketMessageType.Text, true));
                    case FirstReceive.Close:
                        return ValueTask.FromResult(CloseResult());
                    case FirstReceive.Fail:
                        _state = WebSocketState.Aborted;
                        return ValueTask.FromException<ValueWebSocketReceiveResult>(new WebSocketException("receive failed"));
                }
            }
            return WaitForCloseOrCancellation(token);
        }
        private async ValueTask<ValueWebSocketReceiveResult> WaitForCloseOrCancellation(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            await _close.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            return CloseResult();
        }
        private ValueWebSocketReceiveResult CloseResult()
        {
            _closeStatus = WebSocketCloseStatus.NormalClosure;
            _state = WebSocketState.CloseReceived;
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
        public bool BlockClose { get; init; }
        public bool FailClose { get; init; }
        public bool HoldSend { get; init; }
        public TaskCompletionSource ResumeSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<byte> FirstBytes { get; } = new();
        public bool BlockSends { get; init; }
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sent;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            if (buffer.Count > 0) FirstBytes.Enqueue(buffer[0]);
            if (!BlockSends) Interlocked.Increment(ref Sent);
            Sending.TrySetResult();
            if (HoldSend) return ResumeSend.Task;
            if (BlockSends) return Task.Delay(Timeout.Infinite, token);
            return Task.CompletedTask;
        }
    }
}
