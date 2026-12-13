using System.Buffers;
using BenchmarkDotNet.Attributes;

namespace Websocket.Client.Benchmarks;

/// <summary>Measures the public enqueue path and queue growth, excluding socket I/O.</summary>
[MemoryDiagnoser]
[ShortRunJob]
public class QueuedSendBenchmarks
{
    private const int Count = 50_000;
    private static readonly Uri Url = new("ws://localhost");
    private readonly byte[] _payload = { 65 };
    private ArraySegment<byte> _segment;
    private ReadOnlySequence<byte> _sequence;

    [GlobalSetup]
    public void Setup()
    {
        _segment = new ArraySegment<byte>(_payload);
        _sequence = new ReadOnlySequence<byte>(_payload);
    }

    [Benchmark(OperationsPerInvoke = Count)]
    public int SendArray() => Enqueue(c => c.Send(_payload));

    [Benchmark(OperationsPerInvoke = Count)]
    public int SendSegment() => Enqueue(c => c.Send(_segment));

    [Benchmark(OperationsPerInvoke = Count)]
    public int SendSequence() => Enqueue(c => c.Send(_sequence));

    [Benchmark(OperationsPerInvoke = Count)]
    public int SendString() => Enqueue(c => c.Send("A"));

    [Benchmark(OperationsPerInvoke = Count)]
    public int SendSequenceAsText() => Enqueue(c => c.SendAsText(_sequence));

    private static int Enqueue(Func<WebsocketClient, bool> send)
    {
        using var client = new WebsocketClient(Url);
        for (var i = 0; i < Count; ++i)
        {
            if (!send(client))
                throw new InvalidOperationException("Message was rejected during benchmark.");
        }
        return Count;
    }
}
