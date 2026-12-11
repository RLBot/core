using Google.FlatBuffers;
using RLBot.Flat;

namespace RLBotCS.Server;

/// <summary>
/// Defines the private RLBotSim-to-Core match rejection message.
/// </summary>
/// <remarks>
/// The tracked RLBot protocol has no startup error message. This message is an
/// extension for RLBotSim only. It does not change the tracked schema
/// submodule.
///
/// Wire format:
/// <list type="bullet">
/// <item>The packet uses the same 2-byte big-endian length prefix as other
/// protocol packets.</item>
/// <item>The body is a <c>CorePacket</c>.</item>
/// <item>The <c>CoreMessage</c> union discriminator is 11 decimal. This is the
/// next free value after <c>PingResponse</c> (10).</item>
/// <item>The union payload is a table named <c>MatchRejected</c>.</item>
/// <item>Table field 0 is <c>reason:string</c>. RLBotSim must send the
/// field.</item>
/// </list>
///
/// RLBotSim sends exactly one <c>FieldInfo</c> or <c>MatchRejected</c> reply for
/// each <c>MatchConfiguration</c> that it receives. Core matches replies to
/// requests in order. A stopped or replaced request keeps its place in the
/// queue until its reply arrives. If a reply is missing, the following replies
/// cannot be matched to their requests.
///
/// Core starts the match agents after it receives <c>FieldInfo</c> for the
/// accepted configuration. Core sends <c>StartCommand</c> after <c>FieldInfo</c>
/// and after every agent reports ready.
///
/// Core sends no error message to clients because the client protocol has no
/// startup error message.
/// </remarks>
internal static class SimulationMatchRejection
{
    /// <summary>The CoreMessage union discriminator for MatchRejected.</summary>
    public const byte UnionDiscriminator = 11;

    /// <summary>Reads the rejection reason from a CorePacket.</summary>
    /// <returns>The reason, or null if the packet has no reason string.</returns>
    public static string? ReadReason(CorePacket packet) =>
        packet.Message<MatchRejectedTable>()?.Reason;
}

/// <summary>
/// The private MatchRejected table. Table field 0 is the reason string.
/// </summary>
internal struct MatchRejectedTable : IFlatbufferObject
{
    private Table _table;

    public ByteBuffer ByteBuffer => _table.bb;

    public void __init(int index, ByteBuffer buffer) => _table = new Table(index, buffer);

    public MatchRejectedTable __assign(int index, ByteBuffer buffer)
    {
        __init(index, buffer);
        return this;
    }

    /// <summary>The required rejection reason.</summary>
    public string? Reason
    {
        get
        {
            int offset = _table.__offset(4);
            return offset != 0 ? _table.__string(offset + _table.bb_pos) : null;
        }
    }

    /// <summary>Writes a MatchRejected table to a FlatBufferBuilder.</summary>
    public static Offset<MatchRejectedTable> Create(
        FlatBufferBuilder builder,
        StringOffset reason
    )
    {
        builder.StartTable(1);
        builder.AddOffset(0, reason.Value, 0);
        return new Offset<MatchRejectedTable>(builder.EndTable());
    }
}
