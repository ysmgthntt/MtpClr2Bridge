using System;
using System.IO;
using System.Text;

namespace MtpClr2Bridge.XunitV1.Protocol;

public sealed class BridgeFrameStream
{
    private const int MaxFrameSize = 64 * 1024 * 1024;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _stream;
    private readonly object _writeLock = new object();

    public BridgeFrameStream(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public void WriteMessage(BridgeMessage message)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        string xml = BridgeMessageSerializer.Serialize(message);
        byte[] payload = Utf8NoBom.GetBytes(xml);
        if (payload.Length > MaxFrameSize)
        {
            throw new InvalidOperationException("Serialized bridge message exceeds maximum frame size.");
        }

        byte[] header =
        [
            (byte)(payload.Length & 0xFF),
            (byte)((payload.Length >> 8) & 0xFF),
            (byte)((payload.Length >> 16) & 0xFF),
            (byte)((payload.Length >> 24) & 0xFF),
        ];

        lock (_writeLock)
        {
            _stream.Write(header, 0, header.Length);
            _stream.Write(payload, 0, payload.Length);
        }
    }

    public BridgeMessage? ReadMessage()
    {
        byte[] header = new byte[4];
        if (!ReadExact(_stream, header, 0, 4))
        {
            return null;
        }

        int length = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
        if (length < 0 || length > MaxFrameSize)
        {
            throw new InvalidDataException("Invalid bridge frame length: " + length);
        }

        byte[] payload = new byte[length];
        if (!ReadExact(_stream, payload, 0, length))
        {
            throw new EndOfStreamException("Unexpected end of stream while reading bridge frame payload.");
        }

        string xml = Utf8NoBom.GetString(payload);
        return BridgeMessageSerializer.Deserialize(xml);

        static bool ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read == 0)
                {
                    if (totalRead == 0)
                    {
                        return false;
                    }

                    throw new EndOfStreamException("Unexpected end of stream while reading bridge frame.");
                }

                totalRead += read;
            }

            return true;
        }
    }
}
