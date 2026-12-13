using System.Security.Cryptography;
using System.Text;

namespace IoT.Infrastructure.Security;

/// <summary>
/// Cifrado autenticado AEAD (<c>AES-256-GCM</c> + <c>HKDF-SHA256</c>) compartido entre <c>IoT.Api</c> e <c>IoT.Worker</c>
/// para proteger tokens salientes de eventos proactivos (Amazon Alexa LWA / SmartThings Callback) en PostgreSQL.
/// </summary>
public static class SmartHomeTokenProtector
{
    private static readonly byte[] HkdfInfo = Encoding.ASCII.GetBytes("IoT.SmartHome.ProactiveGrant.v1");

    public static string Protect(string plaintext, string masterSecret, Guid accountLinkId)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
        {
            return string.Empty;
        }

        byte[] key = DeriveKey(masterSecret);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[16];
        byte[] aad = accountLinkId.ToByteArray();

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag, aad);

        byte[] combined = new byte[1 + nonce.Length + tag.Length + cipherBytes.Length];
        combined[0] = 0x01; // Version 1
        Buffer.BlockCopy(nonce, 0, combined, 1, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, 1 + nonce.Length, tag.Length);
        Buffer.BlockCopy(cipherBytes, 0, combined, 1 + nonce.Length + tag.Length, cipherBytes.Length);
        return Convert.ToBase64String(combined);
    }

    public static string? Unprotect(string? protectedPayload, string masterSecret, Guid accountLinkId)
    {
        if (string.IsNullOrWhiteSpace(protectedPayload))
        {
            return null;
        }

        try
        {
            byte[] combined = Convert.FromBase64String(protectedPayload);
            if (combined.Length < 1 + 12 + 16 || combined[0] != 0x01)
            {
                return null;
            }

            byte[] key = DeriveKey(masterSecret);
            byte[] nonce = combined.AsSpan(1, 12).ToArray();
            byte[] tag = combined.AsSpan(13, 16).ToArray();
            byte[] cipherBytes = combined.AsSpan(29).ToArray();
            byte[] plainBytes = new byte[cipherBytes.Length];
            byte[] aad = accountLinkId.ToByteArray();

            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes, aad);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] DeriveKey(string masterSecret)
    {
        if (string.IsNullOrWhiteSpace(masterSecret) || masterSecret.Length < 16)
        {
            throw new InvalidOperationException("SmartHome master encryption secret is missing or too short.");
        }

        byte[] ikm = Encoding.UTF8.GetBytes(masterSecret);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt: Array.Empty<byte>(), info: HkdfInfo);
    }
}
