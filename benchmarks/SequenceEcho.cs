#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property EnableDefaultContentItems=false
#:project ../src/Websocket.Client/Websocket.Client.csproj

// Run with .NET 10. Standard output is CSV. Every batch checks message contents and order.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Websocket.Client;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
int trial = args.Length == 0 ? 1 : int.Parse(args[0]);
(int Size, int Parts)[] cases = [(1024, 1), (1024, 2), (1024, 4), (1024, 8), (8192, 8), (16384, 8)];
using var cert = CreateCertificate();
Console.WriteLine("trial,round,segments,payload_B,count,msg_per_s,p50_us,p99_us");
foreach (var (size, parts) in trial % 2 == 1 ? cases : cases.Reverse())
    await Measure(size, parts);

async Task Measure(int size, int parts)
{
    const int window = 32, warmups = 2, rounds = 4, firstId = 10_000_000;
    int count = size == 1024 ? 2048 : 1024;
    int total = (warmups + rounds) * count;
    var payloads = Enumerable.Range(firstId, count).Select(id =>
    {
        var prefix = "{\"Id\":" + id + ",\"pad\":\"";
        return Encoding.UTF8.GetBytes(prefix + new string('x', size - prefix.Length - 2) + "\"}");
    }).ToArray();
    var messages = payloads.Select(bytes => Segment.Split(bytes, parts)).ToArray();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var token = timeout.Token;

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, port => port.UseHttps(cert)));
    await using var app = builder.Build();
    var accepted = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    app.UseWebSockets();
    app.Run(async context =>
    {
        Console.Error.WriteLine($"{size} bytes, {parts} parts, {context.Features.Get<ITlsHandshakeFeature>()?.Protocol}");
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        accepted.SetResult(socket);
        await finished.Task.WaitAsync(token);
    });
    await app.StartAsync(token);

    try
    {
        var url = new UriBuilder(app.Urls.Single()) { Scheme = "wss" }.Uri;
        using var client = new WebsocketClient(url, () =>
        {
            var socket = new ClientWebSocket();
            // Pin this run's certificate on this loopback connection only.
            socket.Options.RemoteCertificateValidationCallback = (_, peer, _, _) =>
                peer != null && peer.GetRawCertData().AsSpan().SequenceEqual(cert.RawData);
            return socket;
        }) { IsTextMessageConversionEnabled = false, IsReconnectionEnabled = false, ErrorReconnectTimeout = null };

        var starts = new long[count];
        var latencies = new double[count];
        var batches = Enumerable.Range(0, total / window)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        int received = 0;
        using var subscription = client.MessageReceived.Subscribe(message =>
        {
            int index = received++;
            int position = index % count;
            var batch = batches[index / window];
            if (JsonSerializer.Deserialize<Tick>(message.Binary!).Id != firstId + position)
                batch.TrySetException(new InvalidDataException("Unexpected response ID"));
            latencies[position] = Stopwatch.GetElapsedTime(Volatile.Read(ref starts[position])).TotalMicroseconds;
            if ((index + 1) % window == 0)
                batch.TrySetResult();
        });

        await client.StartOrFail().WaitAsync(token);
        var echo = VerifyAndEcho(await accepted.Task.WaitAsync(token), payloads, total, token);
        for (int phase = 0; phase < warmups + rounds; ++phase)
        {
            long start = Stopwatch.GetTimestamp();
            for (int offset = 0; offset < count; offset += window)
            {
                for (int i = offset; i < offset + window; ++i)
                {
                    Volatile.Write(ref starts[i], Stopwatch.GetTimestamp());
                    if (!client.SendAsText(messages[i]))
                        throw new InvalidOperationException("Queue refused the message");
                }

                var batch = batches[(phase * count + offset) / window].Task;
                if (await Task.WhenAny(batch, echo) == echo)
                    await echo;
                await batch.WaitAsync(token);
            }
            double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (received != (phase + 1) * count)
                throw new InvalidDataException("Unexpected response count");
            if (phase < warmups) continue;
            Array.Sort(latencies);
            double p99 = latencies[(int)Math.Ceiling(count * 0.99) - 1];
            Console.WriteLine($"{trial},{phase - warmups + 1},{parts},{size},{count},{count / seconds:F2},{latencies[count / 2]:F2},{p99:F2}");
        }
        await echo;
    }
    finally
    {
        finished.TrySetResult();
        // The measurement deadline may already have expired.
        await app.StopAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task VerifyAndEcho(WebSocket socket, byte[][] payloads, int total, CancellationToken token)
{
    var buffer = new byte[payloads[0].Length + 1];
    for (int i = 0; i < total; ++i)
    {
        int offset = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(offset), token);
            offset += result.Count;
            if (result.MessageType != WebSocketMessageType.Text || offset >= buffer.Length)
                throw new InvalidDataException("Unexpected message type or length");
        } while (!result.EndOfMessage);

        if (!buffer.AsSpan(0, offset).SequenceEqual(payloads[i % payloads.Length]))
            throw new InvalidDataException("Unexpected bytes or message order");
        await socket.SendAsync(buffer.AsMemory(0, offset), WebSocketMessageType.Text, true, token);
    }
}

static X509Certificate2 CreateCertificate()
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    var names = new SubjectAlternativeNameBuilder();
    names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    var now = DateTimeOffset.UtcNow;
    using var cert = request.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
    // Schannel needs a temporary key container. Nothing is installed in the trust store.
    var data = cert.Export(X509ContentType.Pkcs12);
    try { return X509CertificateLoader.LoadPkcs12(data, null); }
    finally { CryptographicOperations.ZeroMemory(data); }
}

readonly record struct Tick(int Id);

sealed class Segment : ReadOnlySequenceSegment<byte>
{
    public static ReadOnlySequence<byte> Split(byte[] bytes, int parts)
    {
        if (parts == 1) return new ReadOnlySequence<byte>(bytes);
        int width = bytes.Length / parts;
        var first = new Segment { Memory = bytes.AsMemory(0, width) };
        var last = first;
        for (int offset = width; offset < bytes.Length; offset += width)
        {
            var next = new Segment { Memory = bytes.AsMemory(offset, width), RunningIndex = offset };
            last.Next = next;
            last = next;
        }
        return new ReadOnlySequence<byte>(first, 0, last, width);
    }
}
