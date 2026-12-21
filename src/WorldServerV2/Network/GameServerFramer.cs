using System.Buffers;
using System.Buffers.Binary;
using Core.Infrastructure.Cryptography;
using Core.Infrastructure.Network;
using Microsoft.Extensions.Logging;

namespace WorldServerV2.Network;

/// <summary>
/// Packet framer for the WAR game server protocol.
///
/// Incoming wire format (client → server):
/// <code>
/// [uint16 BE] packetSize
/// [uint16]    SequenceID  ┐
/// [uint16]    SessionID   │
/// [uint16]    Unk1        ├ 8-byte header (encrypted when RC4 is active)
/// [uint8]     Unk2        │
/// [uint8]     Opcode      ┘
/// [packetSize + 2 bytes]  Payload (encrypted when RC4 is active)
/// </code>
///
/// Outgoing wire format (server → client):
/// <code>
/// [uint16 BE] payloadSize (excludes size prefix and opcode)
/// [uint8]     Opcode
/// [N bytes]   Payload
/// </code>
/// </summary>
public sealed class GameServerFramer : IPacketFramer
{
    private const int SizePrefix = sizeof(ushort);
    private const int HeaderSize = 8; // SequenceID(2) + SessionID(2) + Unk1(2) + Unk2(1) + Opcode(1)
    private const int OpcodeSize = sizeof(byte);
    private const int OpcodeOffsetInHeader = 7; // Opcode is the last byte of the 8-byte header
    private const int PayloadSizeAdjustment = 2; // payload length = packetSize + 2

    private readonly ILogger<GameServerFramer> _logger;
    
    private byte[]? _key;
    
    public bool IsEncryptionEnabled => _key != null;
    
    private readonly ArrayBufferWriter<byte> _payloadWriter = new(256);
    internal Func<byte, ReadOnlySpan<byte>, Action<long, bool>?>? ObservePayload { get; set; }
    
    public GameServerFramer(ILogger<GameServerFramer> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public bool TryExtractPacket(ref Memory<byte> buffer, out ReadOnlyMemory<byte> packet)
    {
        packet = default;

        if (buffer.Length < SizePrefix)
            return false;

        var packetSize = BinaryPrimitives.ReadUInt16BigEndian(buffer.Span[..SizePrefix]);
        var payloadLength = packetSize + PayloadSizeAdjustment;
        var totalLength = SizePrefix + HeaderSize + payloadLength;

        if (buffer.Length < totalLength)
            return false;

        var opcode = buffer.Span[SizePrefix + OpcodeOffsetInHeader];
        var mutablePacket = buffer[..(SizePrefix + HeaderSize + payloadLength)];

        // Decrypt in-place (length-preserving!) — zero allocations
        if (IsEncryptionEnabled)
            MythicRc4.Decrypt(new ReadOnlySpan<byte>(_key), mutablePacket.Span[SizePrefix..]);

        buffer = buffer[totalLength..];
        packet = mutablePacket[SizePrefix..^PayloadSizeAdjustment]; // implicit Memory<byte> → ReadOnlyMemory<byte>

        // Ignore checksum for encryption packet
        if (opcode == (byte)Opcodes.F_ENCRYPTKEY)
            return true;
        
        var computedChecksum = mutablePacket.Span[..^PayloadSizeAdjustment].ComputeChecksum();
        var checksum = BinaryPrimitives.ReadUInt16BigEndian(mutablePacket.Span[^PayloadSizeAdjustment..]);
        if (computedChecksum != checksum)
        {
            _logger.LogInformation("Invalid checksum for opcode {Opcode} computed {ComputedChecksum:X4}, expected {Checksum:X4}", (Opcodes)opcode, computedChecksum, checksum);
            return false; // Invalid checksum, discard packet
        }
        
        return true;
    }

    /// <inheritdoc />
    public byte ExtractOpcode(ReadOnlySpan<byte> packet, out int payloadOffset)
    {
        // The opcode is the last byte of the 8-byte header.
        // The payload begins immediately after the header.
        payloadOffset = HeaderSize;
        return packet[OpcodeOffsetInHeader];
    }

    /// <inheritdoc />
    public ReadOnlyMemory<byte> CreatePacket<T>(byte opcode, T payload, IPacketSerializer serializer)
        => CreatePacket(opcode, payload, serializer, out _);

    public ReadOnlyMemory<byte> CreatePacket<T>(byte opcode, T payload, IPacketSerializer serializer,
        out Action<long, bool>? onWrite)
    {
        // Several region and RPC threads may send through one connection.
        lock (_payloadWriter)
            return BuildPacket(opcode, payload, serializer, out onWrite);
    }

    private ReadOnlyMemory<byte> BuildPacket<T>(byte opcode, T payload, IPacketSerializer serializer,
        out Action<long, bool>? onWrite)
    {
        _payloadWriter.ResetWrittenCount();
        serializer.Serialize(_payloadWriter, payload);
        var payloadSize = _payloadWriter.WrittenCount;
        
        // Outgoing: [uint16 BE payloadSize][opcode][payload]
        var packet = new byte[SizePrefix + OpcodeSize + payloadSize];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, SizePrefix), (ushort)payloadSize);
        packet[SizePrefix] = opcode;
        _payloadWriter.WrittenSpan.CopyTo(packet.AsSpan(SizePrefix + OpcodeSize));
        try { onWrite = ObservePayload?.Invoke(opcode, _payloadWriter.WrittenSpan); }
        catch { onWrite = null; }
        
        // Decrypt in-place (length-preserving!)
        if (IsEncryptionEnabled)
            MythicRc4.Encrypt(new ReadOnlySpan<byte>(_key), packet.AsSpan()[(SizePrefix)..]);

        return packet;
    }
    
    public void SetEncryptionKey(ReadOnlySpan<byte> keyData)
    {
        if (keyData.Length != 256)
            throw new ArgumentException("RC4 key must be 256 bytes");
            
        _key = keyData.ToArray();
    }
}
