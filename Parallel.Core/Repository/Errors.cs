// Copyright 2026 Entex Interactive

namespace Parallel.Core.Repository
{
    /// <summary>Data in the vault failed verification (hash, authentication tag, or blob ID mismatch).</summary>
    public sealed class CorruptDataException : Exception
    {
        public CorruptDataException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>The passphrase does not unlock any key in the vault.</summary>
    public class WrongPassphraseException : Exception
    {
        public WrongPassphraseException() : base("Wrong passphrase: it does not unlock any key in this vault.") { }

        protected WrongPassphraseException(string message) : base(message) { }
    }

    /// <summary>The vault is protected with a passphrase and none was given.</summary>
    public sealed class PassphraseRequiredException() : WrongPassphraseException("This vault is protected with a passphrase.");

    /// <summary>The location does not contain a Parallel vault.</summary>
    public sealed class VaultNotFoundException : Exception
    {
        public VaultNotFoundException(string location) : base($"No Parallel vault found at {location}. Run 'parallel vaults add' to create one.") { }
    }

    /// <summary>Another process holds a conflicting lock.</summary>
    public sealed class VaultLockedException : Exception
    {
        public VaultLockedException(string message) : base(message) { }
    }

    /// <summary>Writing to the vault failed. The backup cannot continue.</summary>
    public sealed class VaultWriteException : Exception
    {
        public VaultWriteException(Exception inner) : base($"Writing to the vault failed: {inner.Message}", inner) { }
    }

    /// <summary>A blob was requested that the index does not know about.</summary>
    public sealed class MissingBlobException : Exception
    {
        public MissingBlobException(string id) : base($"Blob {id} is not in the vault index.") { }
    }
}
