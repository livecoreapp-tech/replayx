using System;
using System.Text;

namespace GamingApp.Services;

/// <summary>
/// Obfuscatie voor gevoelige configuratiewaarden.
/// Voorkomt dat IP-adressen en poorten als platte tekst in de binary staan.
/// </summary>
internal static class SecureConfig
{
    private const byte XorKey = 0x42;

    /// <summary>
    /// Decodeert een XOR+Base64-gecodeerde string naar de oorspronkelijke waarde.
    /// </summary>
    private static string Decode(string encoded)
    {
        try
        {
            var xored = Convert.FromBase64String(encoded);
            var bytes = new byte[xored.Length];
            for (int i = 0; i < xored.Length; i++)
                bytes[i] = (byte)(xored[i] ^ XorKey);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return string.Empty;
        }
    }

    // Gegevens XOR 0x42 → Base64 (obfuscatie)
    private const string ServerUrlEncoded = "KjY2MnhtbXN7cGxzdHpsc2x2cHh6cnty";

    /// <summary>
    /// Standaard server-URL (gecodeerd opgeslagen, niet als platte tekst in de binary).
    /// </summary>
    internal static string ServerUrl => Decode(ServerUrlEncoded);
}
