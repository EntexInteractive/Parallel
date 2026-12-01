// Copyright 2026 Entex Interactive

using System.Security.Cryptography;

namespace Parallel.Core.Crypto
{
    /// <summary>
    /// The vault's secret key material: one key for AES-256-GCM encryption and one for HMAC-SHA256 blob IDs.
    /// </summary>
    public sealed class MasterKey
    {
        public const int NonceSize = 12;
        public const int TagSize = 16;
        public const int Overhead = NonceSize + TagSize;

        private readonly byte[] _encryptionKey;
        private readonly byte[] _idKey;

        private MasterKey(byte[] encryptionKey, byte[] idKey)
        {
            _encryptionKey = encryptionKey;
            _idKey = idKey;
        }

        /// <summary>Creates a new random master key.</summary>
        public static MasterKey Generate()
        {
            return new MasterKey(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        }

        /// <summary>Restores a master key from its 64 byte serialized form.</summary>
        public static MasterKey FromBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != 64) throw new CryptographicException("Invalid master key length.");
            return new MasterKey(bytes[..32].ToArray(), bytes[32..].ToArray());
        }

        public byte[] ToBytes()
        {
            byte[] result = new byte[64];
            _encryptionKey.CopyTo(result, 0);
            _idKey.CopyTo(result, 32);
            return result;
        }

        /// <summary>
        /// Computes the ID of a blob: HMAC-SHA256 over its plaintext, as lowercase hex.
        /// Equal content gives equal IDs (dedupe) but IDs do not reveal content to anyone without the key.
        /// </summary>
        public string BlobId(ReadOnlySpan<byte> plaintext)
        {
            return Convert.ToHexStringLower(HMACSHA256.HashData(_idKey, plaintext));
        }

        /// <summary>Encrypts and authenticates data: nonce | ciphertext | tag.</summary>
        public byte[] Seal(ReadOnlySpan<byte> plaintext)
        {
            return Seal(_encryptionKey, plaintext);
        }

        /// <summary>Decrypts data produced by <see cref="Seal(ReadOnlySpan{byte})"/>.</summary>
        /// <exception cref="CryptographicException">The data was modified or the key is wrong.</exception>
        public byte[] Open(ReadOnlySpan<byte> sealedData)
        {
            return Open(_encryptionKey, sealedData);
        }

        internal static byte[] Seal(byte[] key, ReadOnlySpan<byte> plaintext)
        {
            byte[] output = new byte[plaintext.Length + Overhead];
            Span<byte> nonce = output.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using AesGcm aes = new(key, TagSize);
            aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize, plaintext.Length), output.AsSpan(NonceSize + plaintext.Length, TagSize));
            return output;
        }

        internal static byte[] Open(byte[] key, ReadOnlySpan<byte> sealedData)
        {
            if (sealedData.Length < Overhead) throw new CryptographicException("Encrypted data is truncated.");
            int length = sealedData.Length - Overhead;
            byte[] plaintext = new byte[length];
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(sealedData[..NonceSize], sealedData.Slice(NonceSize, length), sealedData.Slice(NonceSize + length, TagSize), plaintext);
            return plaintext;
        }
    }
}
