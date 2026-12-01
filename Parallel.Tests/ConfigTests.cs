// Copyright 2026 Entex Interactive

using Parallel.Core.Config;
using Parallel.Core.Engine;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    /// <summary>The connect / backup / retention flow shared by the CLI and the desktop app.</summary>
    public class VaultConnectorTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "parallel-tests", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        private VaultConfig NewVault(string name = "test") => new() { Name = name, Type = VaultType.Local, Path = Path.Combine(_root, "vault-" + name) };

        private static Task<ConnectResult> ConnectAsync(VaultConfig vault, string? newPassphrase, PassphrasePrompt? unlock = null, bool save = true) =>
            VaultConnector.ConnectAsync(vault, _ => Task.FromResult(true), unlock, () => Task.FromResult(newPassphrase), save, null, null, CancellationToken.None);

        [Fact]
        public async Task CreatesAVaultAndRecordsItsId()
        {
            VaultConfig vault = NewVault();
            ConnectResult result = await ConnectAsync(vault, TestVault.Passphrase);

            Assert.True(result.Created);
            Assert.True(result.HasPassphrase);
            Assert.NotNull(vault.VaultId);
            Assert.Equal(TestVault.Passphrase, Secrets.Unprotect(vault.Passphrase));
        }

        [Fact]
        public async Task RejectsAShortPassphrase()
        {
            await Assert.ThrowsAsync<VaultConfigException>(() => ConnectAsync(NewVault(), "short"));
        }

        [Fact]
        public async Task ConnectsAnExistingVaultAskingForItsPassphrase()
        {
            VaultConfig first = NewVault();
            await ConnectAsync(first, TestVault.Passphrase, save: false);
            Assert.Null(first.Passphrase);

            VaultConfig second = NewVault();
            int asked = 0;
            ConnectResult result = await ConnectAsync(second, null, (_, _) =>
            {
                asked++;
                return Task.FromResult<string?>(TestVault.Passphrase);
            });

            Assert.False(result.Created);
            Assert.Equal(1, asked);
            Assert.Equal(first.VaultId, second.VaultId);
        }

        [Fact]
        public async Task OpenRefusesADifferentVaultAtTheSameLocation()
        {
            VaultConfig vault = NewVault();
            await ConnectAsync(vault, null);
            vault.VaultId = new string('0', 64);

            await Assert.ThrowsAsync<VaultConfigException>(() => VaultConnector.OpenAsync(vault, null, null, CancellationToken.None));
        }

        [Fact]
        public async Task CancelledPromptCancels()
        {
            VaultConfig vault = NewVault();
            await ConnectAsync(vault, TestVault.Passphrase, save: false);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VaultConnector.OpenAsync(vault, null, (_, _) => Task.FromResult<string?>(null), CancellationToken.None));
        }

        [Fact]
        public async Task BackupThenRetentionKeepsOnlyWhatThePolicySays()
        {
            VaultConfig vault = NewVault();
            await ConnectAsync(vault, null);
            string source = Path.Combine(_root, "source");
            Directory.CreateDirectory(source);
            vault.Sources.Add(source);

            await using Repository repo = await VaultConnector.OpenAsync(vault, null, null, CancellationToken.None);
            for (int i = 0; i < 3; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(source, "file.txt"), $"version {i}");
                BackupResult backup = await VaultJobs.BackupAsync(repo, VaultJobs.BackupOptionsFor(vault, [], alwaysSnapshot: true), CancellationToken.None);
                Assert.Empty(backup.Errors);
            }

            RetentionResult result = await VaultJobs.ApplyRetentionAsync(repo, new RetentionPolicy { Last = 1 }, null, CancellationToken.None);

            Assert.Equal(2, result.Forgotten);
            Assert.Single(await repo.LoadSnapshotsAsync());
        }
    }
}
