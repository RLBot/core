using Google.FlatBuffers;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;

namespace RLBotCS.Server;

/**
 * Communicates with bots and scripts over TCP according to the spec
 * defined at https://wiki.rlbot.org/framework/sockets-specification/
 */
class SpecStreamWriter(Stream stream)
{
    private static readonly ILogger Logger = Logging.GetLogger("SpecStreamWriter");

    private readonly FlatBufferBuilder _messageBuilder = new(1 << 12);
    private readonly byte[] _messageBuffer = new byte[2 + ushort.MaxValue];
    private byte[]? _stagedBuffer;
    private int _stagedLength;

    private static void WriteBigEndian(ushort value, byte[] buffer)
    {
        buffer[0] = (byte)((value >> 8) & 0xFF);
        buffer[1] = (byte)(value & 0xFF);
    }

    private ArraySegment<byte> GetPayload() =>
        _messageBuilder.DataBuffer.ToArraySegment(
            _messageBuilder.DataBuffer.Position,
            _messageBuilder.DataBuffer.Length - _messageBuilder.DataBuffer.Position
        );

    private ArraySegment<byte> Pack(InterfaceMessageUnion message)
    {
        _messageBuilder.Clear();
        _messageBuilder.Finish(
            InterfacePacket
                .Pack(_messageBuilder, new InterfacePacketT { Message = message })
                .Value
        );
        return GetPayload();
    }

    internal void Write(CoreMessageUnion message)
    {
        var packet = new CorePacketT { Message = message };

        _messageBuilder.Clear();
        _messageBuilder.Finish(CorePacket.Pack(_messageBuilder, packet).Value);
        WritePayload(GetPayload());
    }

    internal bool Write(InterfaceMessageUnion message) => WritePayload(Pack(message));

    private bool WritePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is 0 or > ushort.MaxValue)
        {
            Logger.LogError("Cannot frame a message of {Length} bytes.", payload.Length);
            return false;
        }

        WriteBigEndian((ushort)payload.Length, _messageBuffer);
        payload.CopyTo(_messageBuffer.AsSpan(2));
        stream.Write(_messageBuffer, 0, 2 + payload.Length);
        return true;
    }

    /// <summary>Packs one interface message and keeps its payload for
    /// <see cref="WriteStaged"/>. Returns false when the message cannot fit one
    /// protocol frame.</summary>
    internal bool TryStage(InterfaceMessageUnion message)
    {
        ArraySegment<byte> payload = Pack(message);

        if (payload.Count == 0 || payload.Count > ushort.MaxValue || payload.Array == null)
            return false;

        _stagedBuffer ??= new byte[2 + ushort.MaxValue];
        WriteBigEndian((ushort)payload.Count, _stagedBuffer);
        payload.AsSpan().CopyTo(_stagedBuffer.AsSpan(2));
        _stagedLength = payload.Count;
        return true;
    }

    /// <summary>Writes the payload from the last successful
    /// <see cref="TryStage"/>.</summary>
    internal void WriteStaged() => stream.Write(_stagedBuffer!, 0, 2 + _stagedLength);

    internal void Send() => stream.Flush();
}
