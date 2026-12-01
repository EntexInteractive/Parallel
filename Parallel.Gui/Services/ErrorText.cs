using System.Security.Cryptography;
using Parallel.Core.Config;
using Parallel.Core.Repository;

namespace Parallel.Gui.Services;

/// <summary>Turns engine exceptions into messages for people, matching what the CLI prints.</summary>
public static class ErrorText
{
    public static string Describe(Exception ex) => ex switch
    {
        PassphraseRequiredException => "This vault needs its passphrase.",
        WrongPassphraseException => "The passphrase is not right. If it is saved on this computer, update it on the Vaults page.",
        VaultNotFoundException => "No vault was found at this location. Is the drive connected, or the server reachable?",
        VaultLockedException => ex.Message + " If no other backup is running, remove stale locks on the Maintenance page.",
        CorruptDataException => "The vault contains damaged data: " + ex.Message + " Run a check with \"Read all data\" on the Maintenance page.",
        VaultConfigException or ArgumentException => ex.Message,
        CryptographicException => ex.Message,
        UnauthorizedAccessException => "Access denied: " + ex.Message,
        IOException or HttpRequestException => "Could not reach the vault: " + ex.Message,
        _ => ex.Message,
    };
}
