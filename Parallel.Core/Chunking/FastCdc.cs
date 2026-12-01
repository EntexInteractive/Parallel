// Copyright 2026 Entex Interactive

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Parallel.Core.Chunking
{
    /// <summary>
    /// Chunker parameters stored in the vault config. They must never change for an existing vault,
    /// otherwise identical data would chunk differently and stop deduplicating.
    /// </summary>
    public sealed record ChunkerParameters(
        [property: JsonPropertyName("seed")] ulong Seed,
        [property: JsonPropertyName("min")] int MinSize,
        [property: JsonPropertyName("avg")] int AverageSize,
        [property: JsonPropertyName("max")] int MaxSize)
    {
        public static ChunkerParameters CreateDefault(ulong seed) => new(seed, 256 * 1024, 1024 * 1024, 4 * 1024 * 1024);
    }

    /// <summary>
    /// Content-defined chunking (FastCDC with normalized chunking).
    /// <para>Cut points depend on the data itself, so inserting bytes into a file only changes the chunks around the edit.</para>
    /// </summary>
    public sealed class FastCdc
    {
        private readonly ulong[] _gear = new ulong[256];
        private readonly ulong _maskSmall;
        private readonly ulong _maskLarge;

        public ChunkerParameters Parameters { get; }

        public FastCdc(ChunkerParameters parameters)
        {
            if (parameters.MinSize < 64 || parameters.MinSize >= parameters.AverageSize || parameters.AverageSize >= parameters.MaxSize)
                throw new ArgumentException("Chunk sizes must satisfy 64 <= min < average < max.", nameof(parameters));

            Parameters = parameters;

            // Deterministic gear table from the vault seed (SplitMix64).
            ulong state = parameters.Seed;
            for (int i = 0; i < 256; i++)
            {
                state += 0x9E3779B97F4A7C15UL;
                ulong z = state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                _gear[i] = z ^ (z >> 31);
            }

            int bits = BitOperations.Log2((uint)parameters.AverageSize);
            _maskSmall = TopBits(bits + 2);
            _maskLarge = TopBits(bits - 2);
        }

        private static ulong TopBits(int count) => count <= 0 ? 0 : ulong.MaxValue << (64 - count);

        /// <summary>
        /// Finds the length of the next chunk at the start of <paramref name="data"/>.
        /// </summary>
        /// <param name="data">Available data; at most <see cref="ChunkerParameters.MaxSize"/> bytes are considered.</param>
        public int FindCut(ReadOnlySpan<byte> data)
        {
            int n = Math.Min(data.Length, Parameters.MaxSize);
            if (n <= Parameters.MinSize) return n;

            int normal = Math.Min(Parameters.AverageSize, n);
            ulong hash = 0;
            int i = Parameters.MinSize;

            for (; i < normal; i++)
            {
                hash = (hash << 1) + _gear[data[i]];
                if ((hash & _maskSmall) == 0) return i + 1;
            }

            for (; i < n; i++)
            {
                hash = (hash << 1) + _gear[data[i]];
                if ((hash & _maskLarge) == 0) return i + 1;
            }

            return n;
        }

        /// <summary>
        /// Splits a stream into chunks. Each returned array is owned by the caller.
        /// </summary>
        public async IAsyncEnumerable<byte[]> ChunkAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
        {
            byte[] buffer = new byte[Parameters.MaxSize];
            int filled = 0;
            bool eof = false;

            while (true)
            {
                while (!eof && filled < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(filled), ct);
                    if (read == 0) eof = true;
                    filled += read;
                }

                if (filled == 0) yield break;

                // Only cut early when the buffer is full or the stream ended, so cut points never depend on read sizes.
                int cut = FindCut(buffer.AsSpan(0, filled));
                yield return buffer.AsSpan(0, cut).ToArray();

                Buffer.BlockCopy(buffer, cut, buffer, 0, filled - cut);
                filled -= cut;
            }
        }
    }
}
