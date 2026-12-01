// Copyright 2026 Entex Interactive

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Konscious.Security.Cryptography;

namespace Parallel.Core.Crypto
{
    /// <summary>
    /// Argon2id parameters used to turn a passphrase into a key-wrapping key.
    /// </summary>
    public sealed record KdfParameters(int MemoryKiB, int Iterations, int Parallelism)
    {
        /// <summary>64 MiB, 3 passes, 4 lanes.</summary>
        public static KdfParameters Default { get; } = new(64 * 1024, 3, 4);

        /// <summary>Cheap parameters for tests only.</summary>
        public static KdfParameters Fast { get; } = new(1024, 1, 1);
    }

    /// <summary>
    /// A stored copy of the master key, encrypted with a key derived from a passphrase,
    /// or stored as is for a vault that needs no passphrase (<see cref="Unprotected"/>).
    /// A vault can have several key files (for example to change the passphrase).
    /// </summary>
    public sealed class KeyFile
    {
        public const string NoKdf = "none";

        [JsonPropertyName("version")] public int Version { get; init; } = 1;
        [JsonPropertyName("kdf")] public string Kdf { get; init; } = "argon2id";
        [JsonPropertyName("memoryKiB")] public int MemoryKiB { get; init; }
        [JsonPropertyName("iterations")] public int Iterations { get; init; }
        [JsonPropertyName("parallelism")] public int Parallelism { get; init; }
        [JsonPropertyName("salt")] public byte[] Salt { get; init; } = [];
        [JsonPropertyName("data")] public byte[] Data { get; init; } = [];
        [JsonPropertyName("created")] public DateTimeOffset Created { get; init; }
        [JsonPropertyName("host")] public string Host { get; init; } = string.Empty;

        /// <summary>True if this key file needs a passphrase.</summary>
        [JsonIgnore] public bool IsProtected => Kdf != NoKdf;

        /// <summary>
        /// A key file anyone with access to the vault can use. Data stays encrypted and tamper-checked,
        /// but reading it only requires access to the storage.
        /// </summary>
        public static KeyFile Unprotected(MasterKey key) => new()
        {
            Kdf = NoKdf,
            Data = key.ToBytes(),
            Created = DateTimeOffset.UtcNow,
            Host = Environment.MachineName,
        };

        public static KeyFile Create(MasterKey key, string passphrase, KdfParameters parameters)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            byte[] wrappingKey = Derive(passphrase, salt, parameters);
            return new KeyFile
            {
                MemoryKiB = parameters.MemoryKiB,
                Iterations = parameters.Iterations,
                Parallelism = parameters.Parallelism,
                Salt = salt,
                Data = MasterKey.Seal(wrappingKey, key.ToBytes()),
                Created = DateTimeOffset.UtcNow,
                Host = Environment.MachineName,
            };
        }

        /// <summary>Unwraps the master key, or returns null if the passphrase is wrong.</summary>
        public MasterKey? TryUnlock(string passphrase)
        {
            if (Kdf == NoKdf) return MasterKey.FromBytes(Data);
            if (Kdf != "argon2id") throw new NotSupportedException($"Unsupported key derivation: {Kdf}");
            byte[] wrappingKey = Derive(passphrase, Salt, new KdfParameters(MemoryKiB, Iterations, Parallelism));
            try
            {
                return MasterKey.FromBytes(MasterKey.Open(wrappingKey, Data));
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static byte[] Derive(string passphrase, byte[] salt, KdfParameters p)
        {
            using Argon2id argon = new(Encoding.UTF8.GetBytes(passphrase))
            {
                Salt = salt,
                MemorySize = p.MemoryKiB,
                Iterations = p.Iterations,
                DegreeOfParallelism = p.Parallelism,
            };
            return argon.GetBytes(32);
        }
    }
}
