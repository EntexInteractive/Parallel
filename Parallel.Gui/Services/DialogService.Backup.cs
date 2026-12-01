using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Parallel.Core.Config;
using Parallel.Core.Engine;

namespace Parallel.Gui.Services;

/// <summary>A new vault to connect, as entered in the add-vault dialog. Secrets in <see cref="Vault"/> are already protected.</summary>
public sealed record AddVaultRequest(VaultConfig Vault, bool SavePassphrase);

/// <summary>The passphrase chosen for a new vault: null <see cref="Passphrase"/> means none.</summary>
public sealed record NewPassphraseChoice(string? Passphrase);

/// <summary>Where and how to restore. A null <see cref="Target"/> restores to the original locations.</summary>
public sealed record RestoreChoice(string? Target, OverwriteMode Overwrite, bool DryRun);

public partial interface IDialogService
{
    /// <summary>Asks for an existing passphrase. Null if cancelled.</summary>
    Task<string?> PromptPassphraseAsync(string title, string message);

    /// <summary>Asks for a new passphrase (typed twice), or none. Null if cancelled.</summary>
    Task<NewPassphraseChoice?> ChooseNewPassphraseAsync(string title, bool remote, bool allowNone);

    Task<AddVaultRequest?> AddVaultAsync(IReadOnlyCollection<string> existingNames);

    Task<RestoreChoice?> ChooseRestoreAsync(string what, bool canRestoreInPlace);

    /// <summary>Shows a block of text the user can select, copy or save to a file.</summary>
    Task ShowTextAsync(string title, string intro, string text, string suggestedFileName);
}

public sealed partial class DialogService
{
    public async Task<string?> PromptPassphraseAsync(string title, string message)
    {
        var box = new TextBox { PasswordChar = '•', MinWidth = 360 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(message));
        panel.Children.Add(box);

        string? result = null;
        var window = CreateWindow(title, panel);
        void Accept()
        {
            if (string.IsNullOrEmpty(box.Text)) return;
            result = box.Text;
            window.Close();
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Accept();
        };
        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), ("Unlock", true, Accept)));
        window.Opened += (_, _) => box.Focus();
        await ShowAsync(window);
        return result;
    }

    public async Task<NewPassphraseChoice?> ChooseNewPassphraseAsync(string title, bool remote, bool allowNone)
    {
        var protect = new RadioButton
        {
            GroupName = "pp", IsChecked = true,
            Content = "Protect it with a passphrase" + (remote ? " (recommended for cloud and SSH storage)" : " (recommended if the drive leaves your home)"),
        };
        var none = new RadioButton
        {
            GroupName = "pp",
            Content = "No passphrase" + (remote ? " (anyone with the storage login can read your files)" : " (just plug the drive in to restore)"),
        };
        var first = new TextBox { PasswordChar = '•', PlaceholderText = $"At least {VaultConnector.MinimumPassphraseLength} characters" };
        var second = new TextBox { PasswordChar = '•', PlaceholderText = "Repeat passphrase" };
        var error = ErrorLine();

        var panel = new StackPanel { Spacing = 8, Width = 520 };
        if (allowNone)
        {
            panel.Children.Add(Text("With a passphrase, nobody can read the backups without it (you will need it to restore on a new machine). " +
                                    "Without one, anyone who gets hold of the storage can read them, like Windows File History or Time Machine."));
            panel.Children.Add(protect);
            panel.Children.Add(none);
        }

        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(Field("Passphrase"));
        fields.Children.Add(first);
        fields.Children.Add(second);
        var warning = Text("If you lose the passphrase, the backups cannot be recovered by anyone. Write it down somewhere that is not this computer.");
        warning.Classes.Add("warning");
        fields.Children.Add(warning);
        panel.Children.Add(fields);
        panel.Children.Add(error);
        none.IsCheckedChanged += (_, _) => fields.IsVisible = none.IsChecked != true;

        NewPassphraseChoice? result = null;
        var window = CreateWindow(title, panel);
        void Accept()
        {
            if (allowNone && none.IsChecked == true)
            {
                result = new NewPassphraseChoice(null);
                window.Close();
                return;
            }

            string p1 = first.Text ?? string.Empty;
            if (p1.Length < VaultConnector.MinimumPassphraseLength)
            {
                ShowError(error, $"Use at least {VaultConnector.MinimumPassphraseLength} characters.");
                return;
            }

            if (p1 != second.Text)
            {
                ShowError(error, "The passphrases do not match.");
                return;
            }

            result = new NewPassphraseChoice(p1);
            window.Close();
        }

        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), ("OK", true, Accept)));
        window.Opened += (_, _) => first.Focus();
        await ShowAsync(window);
        return result;
    }

    public async Task<AddVaultRequest?> AddVaultAsync(IReadOnlyCollection<string> existingNames)
    {
        var name = new TextBox { PlaceholderText = "e.g. External drive" };
        var type = new ComboBox
        {
            ItemsSource = new[] { "Local folder, external drive or mounted NAS", "S3-compatible bucket (AWS, Storj, Wasabi, MinIO...)", "SSH server (SFTP)" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // Local
        var localPath = new TextBox { PlaceholderText = OperatingSystem.IsWindows() ? @"E:\ParallelVault" : "/media/backup/parallel" };
        var browse = new Button { Content = "Browse…" };
        var localRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        localRow.Children.Add(localPath);
        Grid.SetColumn(browse, 1);
        localRow.Children.Add(browse);
        var local = Section(Field("Vault folder"), localRow);

        // S3
        var endpoint = new TextBox { PlaceholderText = "https://s3.us-east-1.amazonaws.com" };
        var bucket = new TextBox();
        var prefix = new TextBox { Text = "parallel" };
        var region = new TextBox { PlaceholderText = "Optional" };
        var accessKey = new TextBox();
        var secretKey = new TextBox { PasswordChar = '•' };
        var s3 = Section(Field("Endpoint URL"), endpoint, Field("Bucket"), bucket, Field("Prefix inside the bucket"), prefix,
            Field("Region"), region, Field("Access key"), accessKey, Field("Secret key"), secretKey);

        // SFTP
        var host = new TextBox { PlaceholderText = "host or host:port" };
        var user = new TextBox();
        var remotePath = new TextBox { PlaceholderText = "/srv/backup/parallel" };
        var keyFile = new TextBox { PlaceholderText = "Optional: private key file instead of a password" };
        var password = new TextBox { PasswordChar = '•', PlaceholderText = "Password, or the key's passphrase (empty if none)" };
        var sftp = Section(Field("Server"), host, Field("User"), user, Field("Absolute folder on the server"), remotePath,
            Field("Private key file"), keyFile, Field("Password"), password);

        var save = new CheckBox
        {
            Content = "Save the vault passphrase on this computer (needed for automatic versions)", IsChecked = true,
        };
        var error = ErrorLine();

        var panel = new StackPanel { Spacing = 6, Width = 540 };
        panel.Children.Add(Text("Connects a vault, or creates a new one if the location is empty."));
        panel.Children.Add(Field("Name"));
        panel.Children.Add(name);
        panel.Children.Add(Field("Where should backups be stored?"));
        panel.Children.Add(type);
        panel.Children.Add(local);
        panel.Children.Add(s3);
        panel.Children.Add(sftp);
        panel.Children.Add(save);
        panel.Children.Add(error);

        void SyncType()
        {
            local.IsVisible = type.SelectedIndex == 0;
            s3.IsVisible = type.SelectedIndex == 1;
            sftp.IsVisible = type.SelectedIndex == 2;
        }

        type.SelectionChanged += (_, _) => SyncType();
        SyncType();

        AddVaultRequest? result = null;
        var window = CreateWindow("Add vault", panel);
        browse.Click += async (_, _) =>
        {
            var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the vault folder" });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } picked) localPath.Text = picked;
        };

        static string? T(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

        void Accept()
        {
            string? vaultName = T(name);
            if (vaultName == null)
            {
                ShowError(error, "Give the vault a name.");
                return;
            }

            if (existingNames.Contains(vaultName, StringComparer.OrdinalIgnoreCase))
            {
                ShowError(error, $"A vault named '{vaultName}' already exists.");
                return;
            }

            var vault = new VaultConfig { Name = vaultName };
            string? missing = null;
            switch (type.SelectedIndex)
            {
                case 0:
                    vault.Type = VaultType.Local;
                    if (T(localPath) is { } path) vault.Path = Path.GetFullPath(path);
                    else missing = "the vault folder";
                    break;
                case 1:
                    vault.Type = VaultType.S3;
                    vault.Address = T(endpoint);
                    vault.Bucket = T(bucket);
                    vault.Path = T(prefix) ?? string.Empty;
                    vault.Region = T(region);
                    vault.Username = T(accessKey);
                    vault.Secret = Secrets.Protect(secretKey.Text);
                    missing = vault.Address == null ? "the endpoint" : vault.Bucket == null ? "the bucket" : vault.Username == null ? "the access key" : vault.Secret == null ? "the secret key" : null;
                    break;
                default:
                    vault.Type = VaultType.Sftp;
                    vault.Address = T(host);
                    vault.Username = T(user);
                    vault.Path = T(remotePath) ?? string.Empty;
                    vault.PrivateKeyFile = T(keyFile);
                    vault.Secret = Secrets.Protect(password.Text);
                    missing = vault.Address == null ? "the server" : vault.Username == null ? "the user" : vault.Path.Length == 0 ? "the folder on the server" : null;
                    break;
            }

            if (missing != null)
            {
                ShowError(error, $"Enter {missing}.");
                return;
            }

            result = new AddVaultRequest(vault, save.IsChecked == true);
            window.Close();
        }

        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), ("Connect", true, Accept)));
        window.Opened += (_, _) => name.Focus();
        await ShowAsync(window);
        return result;
    }

    public async Task<RestoreChoice?> ChooseRestoreAsync(string what, bool canRestoreInPlace)
    {
        var original = new RadioButton { GroupName = "where", Content = "To their original locations", IsChecked = canRestoreInPlace, IsEnabled = canRestoreInPlace };
        var other = new RadioButton { GroupName = "where", Content = "Into another folder", IsChecked = !canRestoreInPlace };
        var target = new TextBox { PlaceholderText = "Folder to restore into" };
        var browse = new Button { Content = "Browse…" };
        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        targetRow.Children.Add(target);
        Grid.SetColumn(browse, 1);
        targetRow.Children.Add(browse);
        var overwrite = new ComboBox
        {
            ItemsSource = new[] { "Replace files that differ from the snapshot", "Never replace existing files", "Always replace existing files" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var dryRun = new CheckBox { Content = "Dry run: only show what would be restored" };
        var error = ErrorLine();

        var panel = new StackPanel { Spacing = 8, Width = 520 };
        panel.Children.Add(Text($"Restore {what}."));
        if (!canRestoreInPlace)
        {
            panel.Children.Add(Hint("This snapshot was made on another operating system, so its files can only be restored into a folder."));
        }

        panel.Children.Add(original);
        panel.Children.Add(other);
        panel.Children.Add(targetRow);
        panel.Children.Add(Field("Existing files"));
        panel.Children.Add(overwrite);
        panel.Children.Add(dryRun);
        panel.Children.Add(error);
        void Sync() => targetRow.IsEnabled = other.IsChecked == true;
        other.IsCheckedChanged += (_, _) => Sync();
        Sync();

        RestoreChoice? result = null;
        var window = CreateWindow("Restore", panel);
        browse.Click += async (_, _) =>
        {
            var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Restore into" });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } picked) target.Text = picked;
        };

        void Accept()
        {
            string? folder = null;
            if (other.IsChecked == true)
            {
                if (string.IsNullOrWhiteSpace(target.Text))
                {
                    ShowError(error, "Choose a folder to restore into.");
                    return;
                }

                folder = Path.GetFullPath(target.Text.Trim());
            }

            var mode = overwrite.SelectedIndex switch { 1 => OverwriteMode.Never, 2 => OverwriteMode.Always, _ => OverwriteMode.IfChanged };
            result = new RestoreChoice(folder, mode, dryRun.IsChecked == true);
            window.Close();
        }

        panel.Children.Add(Buttons(("Cancel", false, () => window.Close()), ("Restore", true, Accept)));
        await ShowAsync(window);
        return result;
    }

    public async Task ShowTextAsync(string title, string intro, string text, string suggestedFileName)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            Height = 340, Width = 600, Classes = { "mono" },
        };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(intro));
        panel.Children.Add(box);
        var window = CreateWindow(title, panel);
        var buttons = Buttons(("Close", true, () => window.Close()));
        var saveButton = new Button { Content = "Save to file…", MinWidth = 88 };
        saveButton.Click += async (_, _) =>
        {
            var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = suggestedFileName });
            if (file?.TryGetLocalPath() is not { } path) return;
            await File.WriteAllTextAsync(path, text);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        };
        buttons.Children.Insert(0, saveButton);
        panel.Children.Add(buttons);
        await ShowAsync(window);
    }

    private static StackPanel Section(params Control[] children)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static TextBlock ErrorLine()
    {
        return new TextBlock { MaxWidth = 540, IsVisible = false, Margin = new Thickness(0, 4, 0, 0), Classes = { "error" } };
    }

    private static void ShowError(TextBlock error, string message)
    {
        error.Text = message;
        error.IsVisible = true;
    }
}
