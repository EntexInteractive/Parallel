// Copyright 2026 Entex Interactive

using System.Security.Cryptography;
using ZstdSharp;

namespace Parallel.Core.Repository
{
    /// <summary>
    /// Optional compression applied before encryption. The first plaintext byte records the encoding.
    /// </summary>
    internal static class Codec
    {
        private const byte Raw = 0;
        private const byte Zstd = 1;

        private static readonly ThreadLocal<Compressor> Compressors = new(() => new Compressor(3));
        private static readonly ThreadLocal<Decompressor> Decompressors = new(() => new Decompressor());

        public static byte[] Encode(ReadOnlySpan<byte> data)
        {
            if (data.Length >= 64)
            {
                Span<byte> compressed = Compressors.Value!.Wrap(data);
                if (compressed.Length < data.Length - 16)
                {
                    byte[] result = new byte[compressed.Length + 1];
                    result[0] = Zstd;
                    compressed.CopyTo(result.AsSpan(1));
                    return result;
                }
            }

            byte[] raw = new byte[data.Length + 1];
            raw[0] = Raw;
            data.CopyTo(raw.AsSpan(1));
            return raw;
        }

        public static byte[] Decode(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) throw new CryptographicException("Empty payload.");
            return data[0] switch
            {
                Raw => data[1..].ToArray(),
                Zstd => Decompressors.Value!.Unwrap(data[1..]).ToArray(),
                _ => throw new CryptographicException($"Unknown payload encoding {data[0]}."),
            };
        }

        public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    }
}
