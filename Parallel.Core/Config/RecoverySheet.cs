// Copyright 2026 Entex Interactive

using System.Text;
using Parallel.Core.Repository;

namespace Parallel.Core.Config
{
    /// <summary>
    /// Builds the recovery sheet: everything needed to restore after this machine is lost (where the vault is, how to log in to it, and the passphrase).
    /// Everything it shows is otherwise only saved on this machine.
    /// </summary>
    public static class RecoverySheet
    {
        public static async Task<string> BuildAsync(VaultConfig vault, CancellationToken ct)
        {
            string passphraseLine;
            string? saved = Secrets.Unprotect(vault.Passphrase);
            if (saved != null)
            {
                passphraseLine = saved;
            }
            else
            {
                try
                {
                    (Repository.Repository repo, string? used) = await VaultConnector.UnlockAsync(VaultConnector.CreateBackend(vault), vault, null, null, ct);
                    await repo.DisposeAsync();
                    passphraseLine = used ?? "none (this vault opens without a passphrase)";
                }
                catch (PassphraseRequiredException)
                {
                    passphraseLine = "(not saved on this machine: the passphrase you chose for this vault)";
                }
                catch (Exception ex) when (ex is IOException or VaultNotFoundException or VaultConfigException or HttpRequestException)
                {
                    passphraseLine = "(could not reach the vault to check; if you chose one, you will need it)";
                }
            }

            StringBuilder sb = new();
            sb.AppendLine("PARALLEL RECOVERY SHEET");
            sb.AppendLine($"Vault \"{vault.Name}\", written on {Environment.MachineName} at {DateTime.Now:yyyy-MM-dd HH:mm}");
            sb.AppendLine("Keep this away from the computer it protects. Anyone with this sheet and the storage can read the backups.");
            sb.AppendLine();

            switch (vault.Type)
            {
                case VaultType.Local:
                    sb.AppendLine("Storage:      folder / external drive / NAS share");
                    sb.AppendLine($"Location:     {vault.Path}");
                    sb.AppendLine("              (on another machine the drive letter or mount point may differ)");
                    break;
                case VaultType.S3:
                    sb.AppendLine("Storage:      S3-compatible bucket");
                    sb.AppendLine($"Endpoint:     {vault.Address}");
                    sb.AppendLine($"Bucket:       {vault.Bucket}");
                    sb.AppendLine($"Prefix:       {vault.Path}");
                    if (vault.Region != null) sb.AppendLine($"Region:       {vault.Region}");
                    sb.AppendLine($"Access key:   {vault.Username}");
                    sb.AppendLine($"Secret key:   {Secrets.Unprotect(vault.Secret)}");
                    break;
                case VaultType.Sftp:
                    sb.AppendLine("Storage:      SSH server (SFTP)");
                    sb.AppendLine($"Server:       {vault.Address}");
                    sb.AppendLine($"User:         {vault.Username}");
                    sb.AppendLine($"Folder:       {vault.Path}");
                    if (vault.PrivateKeyFile != null) sb.AppendLine($"Key file:     {vault.PrivateKeyFile} (keep a copy of this key too)");
                    string? secret = Secrets.Unprotect(vault.Secret);
                    if (!string.IsNullOrEmpty(secret)) sb.AppendLine($"{(vault.PrivateKeyFile != null ? "Key password" : "Password")}:     {secret}");
                    if (vault.HostKey != null) sb.AppendLine($"Host key:     {vault.HostKey}");
                    break;
            }

            if (vault.VaultId != null) sb.AppendLine($"Vault ID:     {vault.VaultId}");
            sb.AppendLine($"Passphrase:   {passphraseLine}");
            sb.AppendLine();
            sb.AppendLine("To restore on a new or repaired machine:");
            sb.AppendLine("  1. Install Parallel: https://github.com/EntexInteractive/Parallel/releases/latest");
            sb.AppendLine("  2. Connect the vault (connect the drive first, if it is one):");
            sb.AppendLine($"       parallel vaults add {Quote(vault.Name)} {AddArguments(vault)}");
            sb.AppendLine("  3. Restore. If this machine has no backups of its own yet, Parallel asks which machine to restore:");
            sb.AppendLine("       parallel restore");
            sb.AppendLine($"     This machine is called {Environment.MachineName}. To restore into a separate folder instead of the original places:");
            sb.AppendLine($"       parallel restore --host {Environment.MachineName} --target <FOLDER>");

            return sb.ToString();
        }

        private static string Quote(string value) => value.Contains(' ') ? $"\"{value}\"" : value;

        private static string AddArguments(VaultConfig v) => v.Type switch
        {
            VaultType.Local => $"--type local --path {Quote(v.Path)}",
            VaultType.S3 => $"--type s3 --address {Quote(v.Address ?? "")} --bucket {Quote(v.Bucket ?? "")} --path {Quote(v.Path)}" + (v.Region != null ? $" --region {v.Region}" : "") + $" --username {Quote(v.Username ?? "")}",
            VaultType.Sftp => $"--type sftp --address {Quote(v.Address ?? "")} --username {Quote(v.Username ?? "")} --path {Quote(v.Path)}" + (v.PrivateKeyFile != null ? $" --key-file {Quote(v.PrivateKeyFile)}" : ""),
            _ => string.Empty,
        };
    }
}
