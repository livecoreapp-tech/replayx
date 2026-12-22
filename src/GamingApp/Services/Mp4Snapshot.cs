using System;
using System.IO;
using System.Text;

namespace GamingApp.Services;

/// <summary>Copies a (possibly still being written) MP4 file up to its last complete top level box.</summary>
public static class Mp4Snapshot
{
    /// <summary>
    /// Writes a stable snapshot of <paramref name="source"/> into <paramref name="workDir"/>.
    /// Returns the snapshot path, or null when no copy could be made (caller then keeps the original).
    /// </summary>
    public static string CopyComplete(string source, string workDir)
    {
        try
        {
            if (string.IsNullOrEmpty(source) || !File.Exists(source)) return null;
            string dst = Path.Combine(workDir, "snap_" + Path.GetFileName(source));
            long srcLen;
            using (var chk = new FileStream(source, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete)) srcLen = chk.Length;
            using var src = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var outp = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.Read);
            long size = src.Length;
            long pos = 0;
            long moofStart = -1;
            int retries = 0;
            var header = new byte[16];
            while (pos + 8 <= size)
            {
                src.Position = pos;
                if (ReadFully(src, header, 8) < 8) break;
                long boxSize = ((long)header[0] << 24) | ((long)header[1] << 16) |
                               ((long)header[2] << 8) | header[3];
                string type = Encoding.ASCII.GetString(header, 4, 4);
                int headerLen = 8;
                if (boxSize == 1)
                {
                    if (ReadFully(src, header, 8, 8) < 8) break;
                    boxSize = 0;
                    for (int i = 0; i < 8; i++) boxSize = (boxSize << 8) | header[8 + i];
                    headerLen = 16;
                }
                else if (boxSize == 0)
                {
                    App.Log("SNAP", $"break size0 type={type} pos={pos} len={size}");
                    break; // extends to EOF: still being written
                }

                if (boxSize < headerLen || pos + boxSize > size)
                {
                    // the size header may be torn while the writer patches it: retry a few times
                    if (retries < 4)
                    {
                        retries++;
                        System.Threading.Thread.Sleep(100);
                        size = src.Length;
                        continue;
                    }
                    App.Log("SNAP", $"onvolledig type={type} size={boxSize} pos={pos} len={size} moofStart={moofStart}");
                    // incomplete box: a still-open moof would reference the missing mdat data
                    if (type == "mdat" && moofStart >= 0)
                    {
                        try { outp.SetLength(moofStart); } catch { }
                    }
                    break;
                }
                retries = 0;

                src.Position = pos;
                long remaining = boxSize;
                var buffer = new byte[65536];
                while (remaining > 0)
                {
                    int want = (int)Math.Min(buffer.Length, remaining);
                    int got = src.Read(buffer, 0, want);
                    if (got <= 0) { remaining = -1; break; }
                    outp.Write(buffer, 0, got);
                    remaining -= got;
                }
                if (remaining != 0) break;
                if (type == "moof") moofStart = pos;
                else if (type == "mdat") moofStart = -1;
                pos += boxSize;
            }
            outp.Flush();
            long copied = outp.Length;
            if (pos <= 0 || copied < 1024)
            {
                try { File.Delete(dst); } catch { }
                App.Log("SNAP", $"te klein: copied={copied} pos={pos} src={srcLen}");
                return null;
            }
            App.Log("SNAP", $"ok {Path.GetFileName(dst)} {copied}/{srcLen} bytes");
            return dst;
        }
        catch (Exception ex)
        {
            App.Log("SNAP", "fout: " + ex.Message);
            return null;
        }
    }

    private static int ReadFully(Stream s, byte[] buffer, int count, int offset = 0)
    {
        int total = 0;
        while (total < count)
        {
            int got = s.Read(buffer, offset + total, count - total);
            if (got <= 0) break;
            total += got;
        }
        return total;
    }
}
