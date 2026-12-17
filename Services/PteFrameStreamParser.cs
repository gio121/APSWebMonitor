namespace ApsMonitor.Services;

/// <summary>
/// Reensambla tramas binarias PTE desde un stream TCP/TLS.
/// Formato de trama PTE (idéntico a UDP 50001):
/// - Byte 0: sync 0xAA
/// - Bytes 1..2: uint16 little-endian con la longitud total de la trama (mín. 7, máx. 65507)
/// - Bytes 3..5: destino, origen y tipo de trama
/// - Bytes 6..len-2: payload
/// - Byte len-1: checksum (suma de todos los bytes anteriores módulo 256)
/// </summary>
public sealed class PteFrameStreamParser
{
    public const byte SyncByte = 0xAA;
    public const int HeaderSize = 6;
    public const int MinFrameSize = 7;
    public const int MaxFrameSize = 65507;

    private readonly List<byte> _buffer = new(4096);

    public int BufferedBytes => _buffer.Count;

    public static byte ComputeChecksum(ReadOnlySpan<byte> bytes)
    {
        byte sum = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            sum = unchecked((byte)(sum + bytes[i]));
        }
        return sum;
    }

    public static bool IsValidFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < MinFrameSize || frame.Length > MaxFrameSize)
            return false;
        if (frame[0] != SyncByte)
            return false;

        int declaredLength = frame[1] | (frame[2] << 8);
        if (declaredLength != frame.Length)
            return false;

        byte expected = ComputeChecksum(frame[..^1]);
        return frame[^1] == expected;
    }

    /// <summary>
    /// Alimenta bytes recibidos del stream TLS y añade a <paramref name="completedFrames"/>
    /// todas las tramas PTE completas y con checksum válido encontradas.
    /// Conserva en el buffer interno cualquier fragmento incompleto para la siguiente lectura.
    /// </summary>
    public int Feed(ReadOnlySpan<byte> chunk, List<byte[]> completedFrames)
    {
        if (chunk.IsEmpty)
            return 0;

        for (int i = 0; i < chunk.Length; i++)
        {
            _buffer.Add(chunk[i]);
        }

        int added = 0;
        int offset = 0;

        while (offset < _buffer.Count)
        {
            if (_buffer[offset] != SyncByte)
            {
                offset++;
                continue;
            }

            int available = _buffer.Count - offset;
            if (available < 3)
            {
                // Aún no tenemos sync + longitud (uint16 LE)
                break;
            }

            int frameLength = _buffer[offset + 1] | (_buffer[offset + 2] << 8);
            if (frameLength < MinFrameSize || frameLength > MaxFrameSize)
            {
                // Falso byte de sincronización; continuar buscando el siguiente 0xAA
                offset++;
                continue;
            }

            if (available < frameLength)
            {
                // Trama fragmentada: esperar a que lleguen los bytes restantes del stream TLS
                break;
            }

            byte sum = 0;
            for (int i = 0; i < frameLength - 1; i++)
            {
                sum = unchecked((byte)(sum + _buffer[offset + i]));
            }

            if (sum != _buffer[offset + frameLength - 1])
            {
                // Checksum inválido: descartar este 0xAA y resincronizar
                offset++;
                continue;
            }

            var frame = new byte[frameLength];
            _buffer.CopyTo(offset, frame, 0, frameLength);
            completedFrames.Add(frame);
            added++;
            offset += frameLength;
        }

        if (offset > 0)
        {
            _buffer.RemoveRange(0, offset);
        }

        return added;
    }

    public void Reset() => _buffer.Clear();
}
