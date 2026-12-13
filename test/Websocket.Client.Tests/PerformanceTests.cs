using System;
using System.Diagnostics;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Websocket.Client.Tests.TestServer;
using Xunit;
using Xunit.Abstractions;

namespace Websocket.Client.Tests
{
#if DEBUG
    public class PerformanceTests(ITestOutputHelper output)
    {
        [Theory]
        [InlineData(10, 0)]
        [InlineData(100, 0)]
        [InlineData(1000, 0)]
        [InlineData(10000, 0)]
        [InlineData(100000, 0)]
        [InlineData(10, 9216)]
        [InlineData(100, 9216)]
        [InlineData(1000, 9216)]
        [InlineData(10000, 9216)]
        public async Task SendingRequests_VerifiesEveryEcho(int count, int padding)
        {
            using var client = new TestContext<SimpleStartup>(null).CreateClient();
            await client.StartOrFail();
            var suffix = new string('A', padding);
            foreach (var queued in new[] { true, false })
            {
                var prefix = queued ? "echo_fast:queued:" : "echo_fast:instant:";
                var received = 0;
                var replies = client.MessageReceived
                    .Where(m => m.Text?.StartsWith("echo_fast:", StringComparison.Ordinal) == true)
                    .Select(m => m.Text)
                    .Do(text => Assert.Equal(prefix + received++ + suffix, text))
                    .Take(count).LastAsync().ToTask();
                var watch = Stopwatch.StartNew();
                using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                for (var i = 0; i < count; i++)
                {
                    var text = prefix + i + suffix;
                    if (queued)
                    {
                        while (!client.Send(text))
                            await Task.Delay(1, deadline.Token);
                    }
                    else
                    {
                        await client.SendInstant(text).WaitAsync(deadline.Token);
                    }
                }
                await replies.WaitAsync(deadline.Token);
                Assert.Equal(count, received);
                output.WriteLine($"{prefix} {received} echoes in {watch.ElapsedMilliseconds} ms");
            }
        }
    }
#endif
}
