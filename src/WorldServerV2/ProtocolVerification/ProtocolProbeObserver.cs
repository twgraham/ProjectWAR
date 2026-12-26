using System.Net;
using System.Threading.Channels;
using Core.Infrastructure.Network;
using WorldServerV2.Network;

namespace WorldServerV2.ProtocolVerification;

internal sealed record ProtocolProbeOptions(string CaptureFile)
{
    internal const string CaptureFileKey = "ProtocolProbe:CaptureFile";
}

internal sealed record ProbePacket(Guid Connection, long Sequence, byte Opcode, byte[] Payload, DateTimeOffset BuiltAt);
internal sealed record ProbeWrite(ProbePacket Packet, DateTimeOffset WrittenAt);

/// <summary>Observe one loopback connection. Only the selected framer gets a callback.</summary>
internal sealed class ProtocolProbeObserver
{
    private const int Capacity = 256;
    private readonly Channel<ProbeWrite> _writes = Channel.CreateBounded<ProbeWrite>(Capacity);
    // ReadOnlyMemory equality uses buffer identity and range, which survive in-place encryption.
    private readonly Dictionary<ReadOnlyMemory<byte>, (byte Opcode, byte[] Payload, DateTimeOffset BuiltAt)> _pending = new();
    private long _sequence;
    private readonly Guid _id = Guid.NewGuid();
    private readonly TaskCompletionSource<IConnectionContext> _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IConnectionContext? _connection;
    private string? _stop;

    internal ChannelReader<ProbeWrite> Writes => _writes.Reader;
    internal Task<IConnectionContext> WaitForAttachmentAsync(CancellationToken cancellationToken) =>
        _attached.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    internal string? StopReason => Volatile.Read(ref _stop);
    internal void Stop(string reason)
    {
        lock (_pending)
        {
            if (_stop != null) return;
            Volatile.Write(ref _stop, reason);
            _pending.Clear();
            _attached.TrySetCanceled();
            _writes.Writer.TryComplete();
            if (_connection is IPacketWriteSource source)
                source.PacketWritten -= Written;
            if (_connection?.PacketFramer is GameServerFramer framer)
                framer.ObservePayload = null;
        }
    }

    internal void Connected(IConnectionContext connection)
    {
        if (connection.RemoteAddress is not { } remote || !IPEndPoint.TryParse(remote, out var endpoint)
            || !IPAddress.IsLoopback(endpoint.Address) || connection.PacketFramer is not GameServerFramer framer
            || connection is not IPacketWriteSource source)
            return;
        lock (_pending)
        {
            if (_stop != null) return;
            if (_connection != null)
            {
                Stop("multiple-loopback-connections");
                return;
            }
            Volatile.Write(ref _connection, connection);
            source.PacketWritten += Written;
            framer.ObservePayload = Capture;
            _attached.TrySetResult(connection);
        }
    }

    internal void Disconnected(IConnectionContext connection, DisconnectReason reason)
    {
        if (connection == Volatile.Read(ref _connection)) Stop("disconnected");
    }

    internal void Capture(ReadOnlyMemory<byte> frame, byte opcode, ReadOnlySpan<byte> payload)
    {
        switch ((Opcodes)opcode)
        {
            case Opcodes.F_PLAYER_STATS:
            case Opcodes.F_PLAYER_HEALTH:
            case Opcodes.F_HIT_PLAYER:
            case Opcodes.F_SET_TARGET:
            case Opcodes.F_UPDATE_STATE when payload.Length >= 4 && payload[2] == 0x1A:
                break;
            default:
                return;
        }

        lock (_pending)
        {
            if (_stop != null) return;
            if (_pending.Count >= Capacity)
            {
                Stop("pending-overflow");
                return;
            }
            _pending.Add(frame, (opcode, payload.ToArray(), DateTimeOffset.UtcNow));
        }
    }

    internal void Written(ReadOnlyMemory<byte> frame, bool success)
    {
        lock (_pending)
        {
            if (_stop != null) return;
            if (!success)
            {
                Stop("write-failed");
                return;
            }
            _sequence++; // Include filtered frames in the connection's write order.
            if (!_pending.Remove(frame, out var capture)) return;
            var packet = new ProbePacket(_id, _sequence, capture.Opcode, capture.Payload, capture.BuiltAt);
            if (!_writes.Writer.TryWrite(new(packet, DateTimeOffset.UtcNow)))
                Stop("overflow");
        }
    }
}
