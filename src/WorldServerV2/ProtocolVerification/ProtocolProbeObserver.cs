using System.Net;
using System.Threading.Channels;
using Core.Infrastructure.Network;
using WorldServerV2.Network;

namespace WorldServerV2.ProtocolVerification;

internal sealed record ProtocolProbeOptions(string CaptureFile, bool ArmorTrial, bool FieldTrials = false);
internal sealed record ProbePacket(Guid Connection, long Sequence, byte Opcode, byte[] Payload, DateTimeOffset BuiltAt);
internal sealed record ProbeWrite(ProbePacket Packet, DateTimeOffset WrittenAt);

/// <summary>Observe one loopback connection. Only the selected framer gets a callback.</summary>
internal sealed class ProtocolProbeObserver(ProtocolProbeOptions options)
{
    private readonly Channel<ProbeWrite> _writes = Channel.CreateBounded<ProbeWrite>(256);
    private readonly Guid _id = Guid.NewGuid();
    private IConnectionContext? _connection;
    private string? _stop;

    internal ChannelReader<ProbeWrite> Writes => _writes.Reader;
    internal IConnectionContext? Connection => Volatile.Read(ref _connection);
    internal string? StopReason => Volatile.Read(ref _stop);
    internal void Stop(string reason) => Interlocked.CompareExchange(ref _stop, reason, null);

    internal void Connected(IConnectionContext connection)
    {
        if (connection.RemoteAddress is not { } remote || !IPEndPoint.TryParse(remote, out var endpoint)
            || !IPAddress.IsLoopback(endpoint.Address) || connection.PacketFramer is not GameServerFramer framer)
            return;
        if (Interlocked.CompareExchange(ref _connection, connection, null) != null)
        {
            Stop("multiple-loopback-connections");
            return;
        }
        framer.ObservePayload = Capture;
    }

    internal void Disconnected(IConnectionContext connection, DisconnectReason reason)
    {
        if (connection == Connection) Stop("disconnected");
    }

    internal Action<long, bool>? Capture(byte opcode, ReadOnlySpan<byte> payload)
    {
        if (StopReason != null) return null;
        switch ((Opcodes)opcode)
        {
            case Opcodes.F_PLAYER_STATS:
            case Opcodes.F_PLAYER_HEALTH:
            case Opcodes.F_HIT_PLAYER:
            case Opcodes.F_SET_TARGET:
            case Opcodes.F_UPDATE_STATE when payload.Length >= 4 && payload[2] == 0x1A:
                break;
            case Opcodes.S_PLAYER_INITTED when options.FieldTrials && payload.Length >= 2:
                payload = payload[..2]; // Runtime OID only; omit identity and position.
                break;
            default:
                return null;
        }

        var bytes = payload.ToArray();
        var builtAt = DateTimeOffset.UtcNow;
        return (sequence, success) =>
        {
            if (!success) Stop(sequence == 0 ? "rejected" : "write-failed");
            else if (!_writes.Writer.TryWrite(new(new(_id, sequence, opcode, bytes, builtAt), DateTimeOffset.UtcNow)))
                Stop("overflow");
        };
    }
}
