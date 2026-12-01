// Copyright 2026 Entex Interactive

using Parallel.Core.Backends;
using Parallel.Core.Crypto;
using Parallel.Core.Engine;
using Parallel.Core.Repository;

namespace Parallel.Tests
{
    public class PassphraseTests
    {
        [Fact]
        public async Task Vault_without_passphrase_opens_with_nothing_and_still_round_trips()
        {
            MemoryBackend backend = new();
            await using (Repository repo = await Repository.InitAsync(backend, null, KdfParameters.Fast, TestVault.SmallPacks, TestVault.SmallChunks))
            {
                Assert.False(await repo.RequiresPassphraseAsync());
                await repo.SaveBlobAsync(Core.Model.BlobType.Data, new byte[] { 1, 2, 3 });
                await repo.FlushAsync();
            }

            await using Repository a = await Repository.OpenAsync(backend, null, TestVault.SmallPacks);
            await using Repository b = await Repository.OpenAsync(backend, "anything", TestVault.SmallPacks);
            Assert.Equal(a.Config.Id, b.Config.Id);
            Assert.Single(a.Index.Packs.SelectMany(p => p.Blobs));
        }

        [Fact]
        public async Task Protected_vault_asks_for_its_passphrase()
        {
            await using TestVault v = await TestVault.CreateAsync();
            Assert.True(await v.Repo.RequiresPassphraseAsync());
            await Assert.ThrowsAsync<PassphraseRequiredException>(() => Repository.OpenAsync(v.Backend, null));
            await Assert.ThrowsAsync<WrongPassphraseException>(() => Repository.OpenAsync(v.Backend, "wrong"));
        }

        [Fact]
        public async Task Passphrase_can_be_added_to_an_open_vault_and_removed_again()
        {
            MemoryBackend backend = new();
            await using Repository repo = await Repository.InitAsync(backend, null, KdfParameters.Fast, TestVault.SmallPacks, TestVault.SmallChunks);

            // Removing the open key is refused unless the passphrase is really stored.
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.RemoveUnprotectedKeysAsync("not-added-yet"));
            Assert.False(await repo.RequiresPassphraseAsync());

            await repo.AddKeyAsync("new secret", KdfParameters.Fast);
            Assert.Equal(1, await repo.RemoveUnprotectedKeysAsync("new secret"));
            Assert.True(await repo.RequiresPassphraseAsync());
            await Assert.ThrowsAsync<PassphraseRequiredException>(() => Repository.OpenAsync(backend, null));
            await using (Repository reopened = await Repository.OpenAsync(backend, "new secret")) Assert.Equal(repo.Config.Id, reopened.Config.Id);

            await repo.AddKeyAsync(null);
            Assert.False(await repo.RequiresPassphraseAsync());
            await using (Repository open = await Repository.OpenAsync(backend, null)) Assert.Equal(repo.Config.Id, open.Config.Id);
        }

        [Fact]
        public async Task Backup_and_restore_work_without_a_passphrase()
        {
            MemoryBackend backend = new();
            await using TestVault v = await TestVault.CreateAsync(backend);
            v.Write("doc.txt", "important");
            BackupResult backup = await v.BackupAsync();

            // A new machine: only the storage is available.
            await using Repository fresh = await Repository.OpenAsync(backend, TestVault.Passphrase);
            await fresh.AddKeyAsync(null);
            await using Repository open = await Repository.OpenAsync(backend, null);
            string target = v.NewTarget();
            await v.RestoreAsync(backup.SnapshotId, target, repo: open);
            Assert.Equal("important", File.ReadAllText(Path.Combine(v.RestoredSource(target), "doc.txt")));
        }
    }
}
