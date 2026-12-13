using System;
using System.Buffers;

namespace Websocket.Client
{
    internal readonly struct RequestMessage
    {
        private RequestMessage(string? text, ReadOnlySequence<byte> bytes)
        {
            Text = text;
            Bytes = bytes;
        }

        // Send(string) rejects null, so the text reference doubles as the discriminator.
        public string? Text { get; }
        public ReadOnlySequence<byte> Bytes { get; }

        public static RequestMessage TextMessage(string text) => new RequestMessage(text, default);
        public static RequestMessage BinaryMessage(byte[] bytes) => new RequestMessage(null, new ReadOnlySequence<byte>(bytes));
        public static RequestMessage BinarySegmentMessage(ArraySegment<byte> segment) => new RequestMessage(null, new ReadOnlySequence<byte>(segment));
        public static RequestMessage BinarySequenceMessage(ReadOnlySequence<byte> bytes) => new RequestMessage(null, bytes);
    }
}
