#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;

namespace GamingApp.Services;

/// <summary>
/// REPLAYX clipvault: clips worden met AES-256-GCM versleuteld. De sleutel wordt met
/// Windows DPAPI gebonden aan het huidige Windows-account. De app speelt een clip af
/// via een tijdelijk afspeelbestand dat na sluiten wordt verwijderd.
///
/// Dit is geen onbeveiligd wachtwoordlabel en geen claim van onbreekbare DRM. Windows
/// laat een beheerder of gebruiker met volledige toegang tot het account technisch altijd
/// verlopen bestanden of geheugens lezen; hier voorkomt het normale kopiëren, openen en
/// browsen buiten REPLAYX.
/// </summary>
public sealed class ClipVault
{
    private const string Magic = "REPLAYX-CLIP-V1";
    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(Magic);
    private const int KeySize = 32;
    private const int SaltSize = 32;
    private const int HeaderSize = 7 + 32 + 12 + 16;

    private static readonly object Gate = new();

    public static string VaultRoot
    {
        get
        {
            string root = Path.Combine(AppPaths.Root, "clip-vault");
            Directory.CreateDirectory(root);
            try
            {
                var dir = new DirectoryInfo(root);
                dir.Attributes |= FileAttributes.Hidden;
            }
            catch { }
            return root;
        }
    }

    public static string PreviewRoot
    {
        get
        {
            string root = Path.Combine(Path.GetTempPath(), "REPLAYX-preview");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    /// <summary>Versleutelt een MP4 op een andere plaats en verwijdert de platte bron.</summary>
    public static string EncryptAndReplace(string plainMp4)
    {
        if (!File.Exists(plainMp4)) throw new FileNotFoundException("Clip ontbreekt", plainMp4);

        string vault = Path.Combine(VaultRoot, Guid.NewGuid().ToString("N") + ".rxclip");
        Encrypt(plainMp4, vault);
        try { File.Delete(plainMp4); } catch { }
        return vault;
    }

    public static bool IsEncrypted(string path)
        => !string.IsNullOrWhiteSpace(path)
           && path.EndsWith(".rxclip", StringComparison.OrdinalIgnoreCase)
           && File.Exists(path);

    public static string PreparePreview(string storedPath)
    {
        if (!File.Exists(storedPath)) throw new FileNotFoundException("Clip ontbreekt", storedPath);

        string preview = Path.Combine(PreviewRoot, Guid.NewGuid().ToString("N") + ".mp4");
        if (!IsEncrypted(storedPath))
        {
            File.Copy(storedPath, preview, true);
            return preview;
        }

        Decrypt(storedPath, preview);
        return preview;
    }

    public static void DeletePreview(string previewPath)
    {
        if (string.IsNullOrWhiteSpace(previewPath)) return;
        try
        {
            if (previewPath.StartsWith(PreviewRoot, StringComparison.OrdinalIgnoreCase)
                && File.Exists(previewPath)) File.Delete(previewPath);
        }
        catch { }
    }

    private static void Encrypt(string input, string output)
    {
        byte[] key = GetKey();
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] plain = File.ReadAllBytes(input);

        using var aes = new AesGcm(key, 16);
        byte[] cipher = new byte[plain.Length];
        aes.Encrypt(nonce, plain, cipher, tag);

        using var fs = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(MagicBytes, 0, MagicBytes.Length);
        fs.Write(nonce, 0, nonce.Length);
        fs.Write(tag, 0, tag.Length);
        fs.Write(cipher, 0, cipher.Length);
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(plain);
    }

    private static void Decrypt(string input, string output)
    {
        byte[] file = File.ReadAllBytes(input);
        if (file.Length < HeaderSize) throw new CryptographicException("Ongeldig REPLAYX clipformaat.");

        for (int i = 0; i < MagicBytes.Length; i++)
            if (file[i] != MagicBytes[i]) throw new CryptographicException("Dit clipbestand is niet versleuteld door REPLAYX.");

        int offset = MagicBytes.Length;
        byte[] nonce = new byte[12];
        Array.Copy(file, offset, nonce, 0, nonce.Length); offset += nonce.Length;
        byte[] tag = new byte[16];
        Array.Copy(file, offset, tag, 0, tag.Length); offset += tag.Length;

        byte[] cipher = new byte[file.Length - offset];
        Array.Copy(file, offset, cipher, 0, cipher.Length);
        byte[] plain = new byte[cipher.Length];
        byte[] key = GetKey();

        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            File.WriteAllBytes(output, plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(file);
            CryptographicOperations.ZeroMemory(cipher);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] GetKey()
    {
        lock (Gate)
        {
            string keyFile = Path.Combine(AppPaths.Root, "clip-vault.key");
            Directory.CreateDirectory(AppPaths.Root);

            if (File.Exists(keyFile))
            {
                try
                {
                    byte[] protectedBytes = File.ReadAllBytes(keyFile);
                    return DpApiCrypt.Unprotect(protectedBytes);
                }
                catch
                {
                    throw new CryptographicException("REPLAYX-vaultsleutel kon niet worden geopend voor dit Windows-account.");
                }
            }

            byte[] key = RandomNumberGenerator.GetBytes(KeySize);
            byte[] protectedKey = DpApiCrypt.Protect(key);
            File.WriteAllBytes(keyFile, protectedKey);
            try
            {
                var fi = new FileInfo(keyFile);
                fi.Attributes |= FileAttributes.Hidden;
            }
            catch { }
            return key;
        }
    }

    private static class DpApiCrypt
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob input, string? description,
            IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description,
            IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private const int CryptProtectUiForbidden = 0x1;

        public static byte[] Protect(byte[] plain)
            => Transform(plain, true);

        public static byte[] Unprotect(byte[] cipher)
            => Transform(cipher, false);

        private static byte[] Transform(byte[] input, bool protect)
        {
            IntPtr pin = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, pin, input.Length);
            var inBlob = new DataBlob { cbData = input.Length, pbData = pin };
            DataBlob outBlob = default;
            IntPtr outPtr = IntPtr.Zero;

            try
            {
                bool ok = protect
                    ? CryptProtectData(ref inBlob, "REPLAYX clipvault sleutel", IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
                if (!ok) throw new CryptographicException("Windows DPAPI-fout " + Marshal.GetLastPInvokeError());

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(pin);
                if (outBlob.pbData != IntPtr.Zero)
                    LocalFree(outBlob.pbData);
            }
        }
    }
}
