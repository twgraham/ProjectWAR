namespace Core.Infrastructure.Network;

/// <summary>Optional transport diagnostics. Handlers must return promptly.</summary>
public interface IPacketWriteSource
{
    /// <summary>
    /// Reports the original frame and whether the stream write completed.
    /// A rejected enqueue also reports false. Success does not imply client receipt.
    /// </summary>
    event Action<ReadOnlyMemory<byte>, bool>? PacketWritten;
}
