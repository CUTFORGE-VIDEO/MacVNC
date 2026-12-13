using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MacVNC.Rfb;

/// <summary>
/// Cryptographic routines for RFB authentication:
/// - Security Type 30: Apple Remote Desktop (ARD) Diffie-Hellman + MD5 + AES-128-ECB
/// - Security Type 2: Standard VNC DES-ECB with bit-reversed key bytes (supports weak keys)
/// </summary>
public static class RfbCrypto
{
    /// <summary>
    /// Computes the Apple ARD (Security Type 30) authentication payload:
    /// Returns (encryptedCredentials[128], clientPublicKey[keyLength]).
    /// Wire order: encryptedCredentials followed immediately by clientPublicKey.
    /// </summary>
    public static (byte[] EncryptedCredentials, byte[] ClientPublicKey) ComputeArdAuth(
        ushort generator,
        ushort keyLength,
        ReadOnlySpan<byte> primeBytes,
        ReadOnlySpan<byte> serverPublicKeyBytes,
        string username,
        string password,
        ReadOnlySpan<byte> fixedPrivateKey = default)
    {
        if (keyLength == 0 || primeBytes.Length != keyLength || serverPublicKeyBytes.Length != keyLength)
            throw new ArgumentException("Paramètres Diffie-Hellman ARD invalides.");

        // BigInteger unsigned big-endian parsing (.NET 8 supports isUnsigned & isBigEndian directly)
        var g = new BigInteger(generator);
        var p = new BigInteger(primeBytes, isUnsigned: true, isBigEndian: true);
        var serverPub = new BigInteger(serverPublicKeyBytes, isUnsigned: true, isBigEndian: true);

        byte[] privBytes;
        if (!fixedPrivateKey.IsEmpty)
        {
            privBytes = fixedPrivateKey.ToArray();
        }
        else
        {
            privBytes = new byte[keyLength];
            RandomNumberGenerator.Fill(privBytes);
            // Ensure private key is strictly in [2, p - 2] by clearing top bit
            privBytes[0] &= 0x7F;
            privBytes[keyLength - 1] |= 0x01;
        }

        var priv = new BigInteger(privBytes, isUnsigned: true, isBigEndian: true);
        if (priv < 2) priv = 2;

        // A = g^a mod p, S = B^a mod p
        var clientPubInt = BigInteger.ModPow(g, priv, p);
        var sharedInt = BigInteger.ModPow(serverPub, priv, p);

        byte[] clientPub = ToFixedBigEndian(clientPubInt, keyLength);
        byte[] sharedSecret = ToFixedBigEndian(sharedInt, keyLength);

        // AES-128 key = MD5(sharedSecret)
        byte[] aesKey = MD5.HashData(sharedSecret);

        // 128-byte credential block:
        // [0..63]: UTF-8 username + NUL + random padding
        // [64..127]: UTF-8 password + NUL + random padding
        byte[] plaintext = new byte[128];
        RandomNumberGenerator.Fill(plaintext);

        WriteArdField(plaintext.AsSpan(0, 64), username);
        WriteArdField(plaintext.AsSpan(64, 64), password);

        // Encrypt with AES-128-ECB, no padding (exact 8 blocks = 128 bytes)
        byte[] encrypted = new byte[128];
        using (var aes = Aes.Create())
        {
            aes.KeySize = 128;
            aes.Key = aesKey;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.EncryptEcb(plaintext, encrypted, PaddingMode.None);
        }

        CryptographicOperations.ZeroMemory(plaintext);
        CryptographicOperations.ZeroMemory(sharedSecret);
        CryptographicOperations.ZeroMemory(aesKey);
        CryptographicOperations.ZeroMemory(privBytes);

        return (encrypted, clientPub);
    }

    private static void WriteArdField(Span<byte> dest64, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
        int len = Math.Min(utf8.Length, 63);
        utf8.AsSpan(0, len).CopyTo(dest64);
        dest64[len] = 0; // NUL terminator; remaining bytes stay random
        CryptographicOperations.ZeroMemory(utf8);
    }

    public static byte[] ToFixedBigEndian(BigInteger value, int length)
    {
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == length)
            return raw;

        byte[] padded = new byte[length];
        if (raw.Length < length)
        {
            Buffer.BlockCopy(raw, 0, padded, length - raw.Length, raw.Length);
        }
        else
        {
            // Should not happen when reduced mod p of length bytes, take least significant bytes
            Buffer.BlockCopy(raw, raw.Length - length, padded, 0, length);
        }
        return padded;
    }

    /// <summary>
    /// Standard VNC Authentication (Security Type 2):
    /// Encrypts 16-byte challenge with DES-ECB using first 8 bytes of password with bit-reversed bytes.
    /// Pure C# DES implementation so weak DES keys never throw CryptographicException.
    /// </summary>
    public static byte[] EncryptVncChallenge(ReadOnlySpan<byte> challenge16, string password)
    {
        if (challenge16.Length != 16)
            throw new ArgumentException("Le challenge VNC doit faire 16 octets.");

        byte[] key = new byte[8];
        byte[] pwBytes = Encoding.Latin1.GetBytes(password ?? string.Empty);
        int copyLen = Math.Min(pwBytes.Length, 8);
        for (int i = 0; i < copyLen; i++)
            key[i] = ReverseBits(pwBytes[i]);

        ulong[] subKeys = VncDes.GenerateSubKeys(key);
        byte[] response = new byte[16];
        VncDes.EncryptBlock(challenge16.Slice(0, 8), response.AsSpan(0, 8), subKeys);
        VncDes.EncryptBlock(challenge16.Slice(8, 8), response.AsSpan(8, 8), subKeys);

        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(pwBytes);
        return response;
    }

    private static byte ReverseBits(byte b)
    {
        byte r = 0;
        for (int i = 0; i < 8; i++)
        {
            r = (byte)((r << 1) | (b & 1));
            b >>= 1;
        }
        return r;
    }

    /// <summary>
    /// Compact FIPS 46-3 DES block cipher (handles all keys including weak/semi-weak keys).
    /// </summary>
    private static class VncDes
    {
        private static readonly byte[] PC1 =
        {
            57,49,41,33,25,17, 9, 1,58,50,42,34,26,18,
            10, 2,59,51,43,35,27,19,11, 3,60,52,44,36,
            63,55,47,39,31,23,15, 7,62,54,46,38,30,22,
            14, 6,61,53,45,37,29,21,13, 5,28,20,12, 4
        };

        private static readonly byte[] PC2 =
        {
            14,17,11,24, 1, 5, 3,28,15, 6,21,10,
            23,19,12, 4,26, 8,16, 7,27,20,13, 2,
            41,52,31,37,47,55,30,40,51,45,33,48,
            44,49,39,56,34,53,46,42,50,36,29,32
        };

        private static readonly byte[] Shifts = { 1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1 };

        private static readonly byte[] IP =
        {
            58,50,42,34,26,18,10, 2,60,52,44,36,28,20,12, 4,
            62,54,46,38,30,22,14, 6,64,56,48,40,32,24,16, 8,
            57,49,41,33,25,17, 9, 1,59,51,43,35,27,19,11, 3,
            61,53,45,37,29,21,13, 5,63,55,47,39,31,23,15, 7
        };

        private static readonly byte[] FP =
        {
            40, 8,48,16,56,24,64,32,39, 7,47,15,55,23,63,31,
            38, 6,46,14,54,22,62,30,37, 5,45,13,53,21,61,29,
            36, 4,44,12,52,20,60,28,35, 3,43,11,51,19,59,27,
            34, 2,42,10,50,18,58,26,33, 1,41, 9,49,17,57,25
        };

        private static readonly byte[] E =
        {
            32, 1, 2, 3, 4, 5, 4, 5, 6, 7, 8, 9,
             8, 9,10,11,12,13,12,13,14,15,16,17,
            16,17,18,19,20,21,20,21,22,23,24,25,
            24,25,26,27,28,29,28,29,30,31,32, 1
        };

        private static readonly byte[] P =
        {
            16, 7,20,21,29,12,28,17, 1,15,23,26, 5,18,31,10,
             2, 8,24,14,32,27, 3, 9,19,13,30, 6,22,11, 4,25
        };

        private static readonly byte[,] S =
        {
            {14,4,13,1,2,15,11,8,3,10,6,12,5,9,0,7, 0,15,7,4,14,2,13,1,10,6,12,11,9,5,3,8, 4,1,14,8,13,6,2,11,15,12,9,7,3,10,5,0, 15,12,8,2,4,9,1,7,5,11,3,14,10,0,6,13},
            {15,1,8,14,6,11,3,4,9,7,2,13,12,0,5,10, 3,13,4,7,15,2,8,14,12,0,1,10,6,9,11,5, 0,14,7,11,10,4,13,1,5,8,12,6,9,3,2,15, 13,8,10,1,3,15,4,2,11,6,7,12,0,5,14,9},
            {10,0,9,14,6,3,15,5,1,13,12,7,11,4,2,8, 13,7,0,9,3,4,6,10,2,8,5,14,12,11,15,1, 13,6,4,9,8,15,3,0,11,1,2,12,5,10,14,7, 1,10,13,0,6,9,8,7,4,15,14,3,11,5,2,12},
            {7,13,14,3,0,6,9,10,1,2,8,5,11,12,4,15, 13,8,11,5,6,15,0,3,4,7,2,12,1,10,14,9, 10,6,9,0,12,11,7,13,15,1,3,14,5,2,8,4, 3,15,0,6,10,1,13,8,9,4,5,11,12,7,2,14},
            {2,12,4,1,7,10,11,6,8,5,3,15,13,0,14,9, 14,11,2,12,4,7,13,1,5,0,15,10,3,9,8,6, 4,2,1,11,10,13,7,8,15,9,12,5,6,3,0,14, 11,8,12,7,1,14,2,13,6,15,0,9,10,4,5,3},
            {12,1,10,15,9,2,6,8,0,13,3,4,14,7,5,11, 10,15,4,2,7,12,9,5,6,1,13,14,0,11,3,8, 9,14,15,5,2,8,12,3,7,0,4,10,1,13,11,6, 4,3,2,12,9,5,15,10,11,14,1,7,6,0,8,13},
            {4,11,2,14,15,0,8,13,3,12,9,7,5,10,6,1, 13,0,11,7,4,9,1,10,14,3,5,12,2,15,8,6, 1,4,11,13,12,3,7,14,10,15,6,8,0,5,9,2, 6,11,13,8,1,4,10,7,9,5,0,15,14,2,3,12},
            {13,2,8,4,6,15,11,1,10,9,3,14,5,0,12,7, 1,15,13,8,10,3,7,4,12,5,6,11,0,14,9,2, 7,11,4,1,9,12,14,2,0,6,10,13,15,3,5,8, 2,1,14,7,4,10,8,13,15,12,9,0,3,5,6,11}
        };

        private static ulong Permute(ulong input, int inputBits, byte[] table)
        {
            ulong output = 0;
            for (int i = 0; i < table.Length; i++)
            {
                output <<= 1;
                output |= (input >> (inputBits - table[i])) & 1UL;
            }
            return output;
        }

        public static ulong[] GenerateSubKeys(ReadOnlySpan<byte> key8)
        {
            ulong key64 = 0;
            for (int i = 0; i < 8; i++) key64 = (key64 << 8) | key8[i];

            ulong k56 = Permute(key64, 64, PC1);
            uint c = (uint)(k56 >> 28) & 0x0FFFFFFF;
            uint d = (uint)k56 & 0x0FFFFFFF;

            ulong[] subKeys = new ulong[16];
            for (int round = 0; round < 16; round++)
            {
                int sh = Shifts[round];
                c = ((c << sh) | (c >> (28 - sh))) & 0x0FFFFFFF;
                d = ((d << sh) | (d >> (28 - sh))) & 0x0FFFFFFF;
                ulong cd = ((ulong)c << 28) | d;
                subKeys[round] = Permute(cd, 56, PC2);
            }
            return subKeys;
        }

        public static void EncryptBlock(ReadOnlySpan<byte> input8, Span<byte> output8, ulong[] subKeys)
        {
            ulong block = 0;
            for (int i = 0; i < 8; i++) block = (block << 8) | input8[i];

            ulong ip = Permute(block, 64, IP);
            uint left = (uint)(ip >> 32);
            uint right = (uint)ip;

            for (int round = 0; round < 16; round++)
            {
                uint prevRight = right;
                ulong expanded = Permute(right, 32, E) ^ subKeys[round];
                uint sOut = 0;
                for (int box = 0; box < 8; box++)
                {
                    int six = (int)((expanded >> (42 - box * 6)) & 0x3F);
                    int row = ((six & 0x20) >> 4) | (six & 0x01);
                    int col = (six >> 1) & 0x0F;
                    sOut = (sOut << 4) | S[box, (row << 4) | col];
                }
                uint f = (uint)Permute(sOut, 32, P);
                right = left ^ f;
                left = prevRight;
            }

            ulong preOutput = ((ulong)right << 32) | left;
            ulong cipher = Permute(preOutput, 64, FP);
            for (int i = 7; i >= 0; i--)
            {
                output8[i] = (byte)(cipher & 0xFF);
                cipher >>= 8;
            }
        }
    }
}
