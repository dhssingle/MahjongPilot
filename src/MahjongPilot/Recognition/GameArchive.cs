using System.IO.Compression;
using System.Text;

namespace MahjongPilot.Recognition;

internal static class GameArchive
{
    private static readonly object Gate = new();
    private static byte[]? archiveBytes;
    private static bool searched;

    public static void Warm()
        => ThreadPool.QueueUserWorkItem(_ => LoadArchive());

    public static byte[]? Read(string entryName)
    {
        byte[]? data = LoadArchive();
        if (data is null) return null;
        return ReadEntry(data, entryName.Replace('\\', '/'));
    }

    private static byte[]? LoadArchive()
    {
        lock (Gate)
        {
            if (searched) return archiveBytes;
            searched = true;
            string? install = FindInstall();
            if (install is null) return null;
            string archives = Path.Combine(install, "archives");
            if (!Directory.Exists(archives)) return null;
            string? path = Directory.EnumerateFiles(archives, "data-*.archive")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (path is null) return null;
            try
            {
                archiveBytes = File.ReadAllBytes(path);
            }
            catch (IOException)
            {
                archiveBytes = null;
            }
            catch (UnauthorizedAccessException)
            {
                archiveBytes = null;
            }
            return archiveBytes;
        }
    }

    private static string? FindInstall()
    {
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            foreach (var package in manager.FindPackagesForUser(string.Empty))
            {
                if (package.Id.Name.Equals("Microsoft.MicrosoftMahjong", StringComparison.OrdinalIgnoreCase))
                    return package.InstalledLocation.Path;
            }
        }
        catch (Exception)
        {
            // WindowsApps cannot always be listed; fall through to a direct probe.
        }

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        try
        {
            return Directory.EnumerateDirectories(root, "Microsoft.MicrosoftMahjong_*")
                .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[]? ReadEntry(byte[] data, string entryName)
    {
        int eocd = FindSignature(data, 0x06054b50);
        if (eocd < 0 || eocd + 22 > data.Length) return null;
        int entries = BitConverter.ToUInt16(data, eocd + 10);
        int cdSize = BitConverter.ToInt32(data, eocd + 12);
        int cdOffset = BitConverter.ToInt32(data, eocd + 16);
        if (cdOffset < 0 || cdSize < 0 || cdOffset + cdSize > data.Length) return null;

        int offset = cdOffset;
        int end = cdOffset + cdSize;
        for (int i = 0; i < entries && offset + 46 <= end; i++)
        {
            if (BitConverter.ToUInt32(data, offset) != 0x02014b50) return null;
            ushort method = BitConverter.ToUInt16(data, offset + 10);
            int compressed = BitConverter.ToInt32(data, offset + 20);
            int uncompressed = BitConverter.ToInt32(data, offset + 24);
            int nameLen = BitConverter.ToUInt16(data, offset + 28);
            int extraLen = BitConverter.ToUInt16(data, offset + 30);
            int commentLen = BitConverter.ToUInt16(data, offset + 32);
            int local = BitConverter.ToInt32(data, offset + 42);
            if (offset + 46 + nameLen > data.Length) return null;
            string name = Encoding.UTF8.GetString(data, offset + 46, nameLen);
            offset += 46 + nameLen + extraLen + commentLen;
            if (!name.Equals(entryName, StringComparison.OrdinalIgnoreCase)) continue;
            return Inflate(data, local, method, compressed, uncompressed);
        }
        return null;
    }

    private static byte[]? Inflate(byte[] data, int local, ushort method, int compressed, int uncompressed)
    {
        if (local < 0 || local + 30 > data.Length) return null;
        if (BitConverter.ToUInt32(data, local) != 0x04034b50) return null;
        int nameLen = BitConverter.ToUInt16(data, local + 26);
        int extraLen = BitConverter.ToUInt16(data, local + 28);
        int payload = local + 30 + nameLen + extraLen;
        if (compressed < 0 || payload + compressed > data.Length) return null;

        if (method == 0)
        {
            var stored = new byte[compressed];
            Buffer.BlockCopy(data, payload, stored, 0, compressed);
            return stored;
        }

        try
        {
            using var input = new MemoryStream(data, payload, compressed, writable: false);
            using Stream decoder = method switch
            {
                8 => new DeflateStream(input, CompressionMode.Decompress),
                34 => new BrotliStream(input, CompressionMode.Decompress),
                _ => throw new InvalidDataException()
            };
            using var output = new MemoryStream(uncompressed > 0 ? uncompressed : compressed);
            decoder.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int FindSignature(byte[] data, uint signature)
    {
        int start = Math.Max(0, data.Length - 22 - 65535);
        for (int i = data.Length - 22; i >= start; i--)
        {
            if (BitConverter.ToUInt32(data, i) == signature) return i;
        }
        return -1;
    }
}
