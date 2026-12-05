using System.IO;
using System.IO.Compression;

namespace LoveLocksCoop;

internal enum Msg : byte
{
    Hello = 1,         // client -> host: proto, mod version, name
    Welcome = 2,       // host -> client: proto, mod version, snapshot id, chunk count
    SnapshotChunk = 3, // host -> client: snapshot id, index, bytes
    Unlock = 4,        // both: fence id, lock id (relayed by host)
    KeyTaken = 5,      // both: fence id, lock id - a key went into someone's inventory
    KeyReturned = 6,   // both: fence id, lock id - a key went back into the bin
    Progress = 7,      // host -> clients: kilograms, locks unlocked
    Toast = 8,         // both: text to show the other players
}

internal static class Wire
{
    public const int Proto = 1;

    public static (MemoryStream ms, BinaryWriter w) Begin(Msg type)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write((byte)type);
        return (ms, w);
    }

    public static byte[] End((MemoryStream ms, BinaryWriter w) m)
    {
        m.w.Flush();
        return m.ms.ToArray();
    }

    public static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    public static byte[] Decompress(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        brotli.CopyTo(output);
        return output.ToArray();
    }
}
