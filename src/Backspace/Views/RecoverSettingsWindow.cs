using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Backspace.Models;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>
/// "Get my backups back" (U355): on a new, borrowed or reinstalled computer,
/// sign in where the backups are, choose the settings found there, type the
/// backups' password when they have one (never another password: owner,
/// 10 December 2026), and see what comes back before anything changes.
/// Afterwards <see cref="OtherComputerFlow"/> asks whether this computer only
/// gets files back or backs up from now on; until then nothing runs.
/// </summary>
internal sealed class RecoverSettingsWindow : Window
{
    internal enum Where { GoogleDrive, Dropbox, OneDrive, OneDriveWork, Folder, S3 }

    private readonly AppConfig _current;
    private CancellationTokenSource? _work;

    /// <summary>Test seams: the search in a place, the cloud sign-in and the
    /// folder picker.</summary>
    internal Func<SettingsRecoveryPlace, CancellationToken, Task<IReadOnlyList<SettingsRecovery.Found>>> Find { get; set; } = SettingsRecovery.FindAsync;
    internal Func<Where, CancellationToken, Task<(SettingsRecoveryPlace? Place, IDisposable? Lease, string? Problem, SettingsRecovery.SignIn? Kept)>> SignIn { get; set; }
    internal Func<Task<string?>> PickFolder { get; set; }
    /// <summary>Puts the chosen copy in place, with the saved-passwords
    /// password when typed and what the search signed in with.</summary>
    internal Func<SettingsRecoveryCopy.Opened, string?, SettingsRecovery.SignIn?, Task<SettingsRecovery.Applied>> Apply { get; set; }
        = (opened, saved, signIn) => SettingsRecovery.ApplyAsync(opened, saved, signIn, ServiceLocator.Config, ServiceLocator.Secrets);

    internal RecoverSettingsWindow(AppConfig current)
    {
        _current = current;
        SignIn = SignInAsync;
        PickFolder = PickFolderAsync;
        Title = "Backspace";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgBase");
        Closed += (_, _) => { try { _work?.Cancel(); } catch (ObjectDisposedException) { } };
        ShowWhere();
    }

    // ---- Building blocks (the look of OtherComputerWindow) ----

    private static TextBlock Text(string text, string? cls = null, double? size = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (cls is not null) t.Classes.Add(cls);
        if (size is { } s) t.FontSize = s;
        return t;
    }

    private static TextBlock Quiet(string text, double size = 12.5)
    {
        var t = Text(text, size: size);
        t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        return t;
    }

    private static TextBlock Problem(string name)
    {
        var t = Text("", size: 12.5);
        t.Name = name;
        t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Danger");
        t.IsVisible = false;
        return t;
    }

    private static Button Option(string icon, string title, string detail, Action click)
    {
        var glyph = new PathIcon { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        glyph[!PathIcon.DataProperty] = new DynamicResourceExtension(icon);
        glyph[!ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Accent");
        var name = new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        name[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgPrimary");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        var words = new StackPanel { Spacing = 2, Children = { name } };
        if (detail.Length > 0) words.Children.Add(Quiet(detail, 12));
        Grid.SetColumn(words, 1);
        row.Children.Add(glyph);
        row.Children.Add(words);
        var button = new Button
        {
            Content = row,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16, 11),
            CornerRadius = new CornerRadius(10),
        };
        button.Classes.Add("ghost");
        button[!Button.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");
        button.Click += (_, _) => click();
        return button;
    }

    private static Button Plain(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, IsDefault = primary };
        b.Classes.Add(primary ? "primary" : "ghost");
        b.Click += (_, _) => click();
        return b;
    }

    private static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10 };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    private void Page(string title, string? why, params Control[] body)
    {
        var head = new StackPanel { Spacing = 6, Children = { Text(title, "card-title") } };
        if (why is not null) head.Children.Add(Text(why, "body"));
        var page = new StackPanel { Margin = new Thickness(32, 28, 32, 24), Spacing = 14, Children = { head } };
        foreach (var c in body) page.Children.Add(c);
        Content = page;
    }

    internal static string WhereName(Where where) => where switch
    {
        Where.GoogleDrive => "Google Drive",
        Where.Dropbox => "Dropbox",
        Where.OneDrive => "OneDrive",
        Where.OneDriveWork => "OneDrive for work or school",
        Where.Folder => "a drive or folder",
        _ => "S3-compatible storage",
    };

    // ---- Step 1: where the backups are ----

    private void ShowWhere()
    {
        Page("Get your backups back",
            "Backspace keeps a copy of your settings with your backups. Choose where your backups are. Nothing changes until you've seen what comes back.",
            Option("Icon.BrandGoogleDrive", "Google Drive", "", () => _ = SearchCloudAsync(Where.GoogleDrive)),
            Option("Icon.BrandDropbox", "Dropbox", "", () => _ = SearchCloudAsync(Where.Dropbox)),
            Option("Icon.BrandOneDrive", "OneDrive", "", () => _ = SearchCloudAsync(Where.OneDrive)),
            Option("Icon.BrandOneDrive", "OneDrive for work or school", "", () => _ = SearchCloudAsync(Where.OneDriveWork)),
            Option("Icon.HardDrive", "A drive or folder", "An external drive, a network share, or a folder on this computer.", () => _ = SearchFolderAsync()),
            Option("Icon.Database", "S3-compatible storage", "Amazon S3, Backblaze B2, Cloudflare R2, Wasabi…", ShowS3),
            Buttons(Plain("Cancel", () => Close(false))));
    }

    // ---- Step 2: the search ----

    private void ShowSearching(string what)
    {
        var bar = new ProgressBar { IsIndeterminate = true, Height = 4 };
        Page("Looking for your settings", what, bar, Buttons(Plain("Cancel", () => { _work?.Cancel(); ShowWhere(); })));
    }

    private CancellationToken Begin()
    {
        try { _work?.Cancel(); } catch (ObjectDisposedException) { }
        _work = new CancellationTokenSource();
        return _work.Token;
    }

    private async Task SearchCloudAsync(Where where)
    {
        var ct = Begin();
        ShowSearching($"Sign in to {WhereName(where)} in your browser. Backspace only reads its own folder there.");
        IDisposable? lease = null;
        try
        {
            var (place, l, problem, kept) = await SignIn(where, ct);
            lease = l;
            if (ct.IsCancellationRequested) return;
            if (place is null) { ShowNothing(where, problem ?? "The sign-in didn't finish."); return; }
            ShowSearching($"Looking in Backspace's folder in {WhereName(where)}…");
            var found = await Find(place, ct);
            if (ct.IsCancellationRequested) return;
            ShowFound(where, found, kept);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ShowNothing(where, ex.Message); }
        finally { lease?.Dispose(); }
    }

    private async Task SearchFolderAsync()
    {
        var folder = await PickFolder();
        if (folder is null) return;
        var ct = Begin();
        ShowSearching($"Looking in {folder} and the folders inside it…");
        try
        {
            var found = await Find(new SettingsRecoveryPlace(folder, Folder: folder), ct);
            if (!ct.IsCancellationRequested) ShowFound(Where.Folder, found, null, folder);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ShowNothing(Where.Folder, ex.Message); }
    }

    private void ShowS3()
    {
        TextBox Field(string name, string watermark, bool secret = false)
            => new() { Name = name, PlaceholderText = watermark, PasswordChar = secret ? '•' : default };
        var endpoint = Field("S3Endpoint", "Endpoint, e.g. s3.eu-central-1.amazonaws.com");
        var region = Field("S3Region", "Region (if your provider needs one)");
        var bucket = Field("S3Bucket", "Bucket");
        var access = Field("S3AccessKey", "Access key");
        var secret = Field("S3SecretKey", "Secret key", secret: true);
        var problem = Problem("S3Problem");
        Page("S3-compatible storage", "The details your backups were set up with. Backspace looks through the whole bucket.",
            endpoint, region, bucket, access, secret, problem,
            Buttons(Plain("Back", ShowWhere), Plain("Look for my settings", () =>
            {
                if (string.IsNullOrWhiteSpace(endpoint.Text) || string.IsNullOrWhiteSpace(bucket.Text)
                    || string.IsNullOrWhiteSpace(access.Text) || string.IsNullOrWhiteSpace(secret.Text))
                {
                    problem.Text = "Fill in the endpoint, the bucket and both keys.";
                    problem.IsVisible = true;
                    return;
                }
                var place = SettingsRecoveryStorage.S3("S3 " + bucket.Text!.Trim(), endpoint.Text!, region.Text, bucket.Text!, null, access.Text!.Trim(), secret.Text!.Trim());
                _ = SearchPlaceAsync(Where.S3, place, new SettingsRecovery.SignIn(S3AccessKey: access.Text!.Trim(), S3SecretKey: secret.Text!.Trim()));
            }, primary: true)));
    }

    private async Task SearchPlaceAsync(Where where, SettingsRecoveryPlace place, SettingsRecovery.SignIn? kept)
    {
        var ct = Begin();
        ShowSearching($"Looking in {place.Display}…");
        try
        {
            var found = await Find(place, ct);
            if (!ct.IsCancellationRequested) ShowFound(where, found, kept);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ShowNothing(where, ex.Message); }
    }

    // ---- Nothing found ----

    private void ShowNothing(Where where, string? problem = null, string? folder = null)
    {
        var lines = new List<Control>();
        if (problem is not null) { var p = Problem("SearchProblem"); p.Text = problem; p.IsVisible = true; lines.Add(p); }
        lines.Add(Quiet("A copy is kept after each backup, from Backspace 1.6.1 on. "
            + "Backups saved elsewhere? Choose another place. Otherwise, set up a backup and connect its destination again: your earlier backups are there to restore."));
        lines.Add(Buttons(Plain("Choose another place", ShowWhere), Plain("Close", () => Close(false))));
        Page(problem is null ? "No settings found there" : "Backspace couldn't look there",
            problem is null ? $"Backspace found no settings copy in {(folder ?? WhereName(where))}." : null, lines.ToArray());
    }

    // ---- Step 3: which settings, and the backups' password if they have one ----

    internal static string SavedLabel(DateTime savedUtc)
        => savedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    private void ShowFound(Where where, IReadOnlyList<SettingsRecovery.Found> found, SettingsRecovery.SignIn? kept, string? folder = null)
    {
        if (found.Count == 0) { ShowNothing(where, folder: folder); return; }
        // One set of settings, its backups without a password: straight to what comes back.
        if (found.Count == 1 && !found[0].Header.NeedsBackupsPassword)
        {
            if (TryOpen(found[0], null, out var only, out var onlyProblem)) ShowSummary(only!, kept, ShowWhere);
            else Page("These settings can't be read", onlyProblem, Buttons(Plain("Back", ShowWhere)));
            return;
        }
        var radios = new List<(RadioButton Radio, SettingsRecovery.Found Copy)>();
        var list = new StackPanel { Spacing = 8 };
        var password = new TextBox { Name = "BackupsPassword", PasswordChar = '•', PlaceholderText = "Password of these backups" };
        var hint = Quiet("The password chosen for these backups when they were set up. It's needed to restore them anyway; no other password is asked.", 12);
        var passwordPanel = new StackPanel { Spacing = 6, Children = { password, hint } };
        var problem = Problem("PasswordProblem");
        SettingsRecovery.Found Chosen() => radios.First(r => r.Radio.IsChecked == true).Copy;
        void Refresh(SettingsRecovery.Found shown) { passwordPanel.IsVisible = shown.Header.NeedsBackupsPassword; problem.IsVisible = false; }
        foreach (var copy in found)
        {
            var h = copy.Header;
            var radio = new RadioButton
            {
                GroupName = "copies",
                IsChecked = radios.Count == 0,
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        Text($"Settings from {(h.Computer.Length > 0 ? h.Computer : "a computer")}", "body"),
                        Quiet($"Saved {SavedLabel(h.SavedUtc)} · {(h.Backups == 1 ? "1 backup" : $"{h.Backups} backups")} · {copy.RelativePath}", 12),
                    },
                },
            };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) Refresh(copy); };
            radios.Add((radio, copy));
            list.Children.Add(radio);
        }
        void Open()
        {
            var chosen = Chosen();
            var typed = password.Text ?? "";
            if (!chosen.Header.NeedsBackupsPassword)
            {
                if (TryOpen(chosen, null, out var opened, out var why)) ShowSummary(opened!, kept, () => ShowFound(where, found, kept, folder));
                else { problem.Text = why; problem.IsVisible = true; }
                return;
            }
            if (typed.Length == 0) { problem.Text = "Type the password of these backups."; problem.IsVisible = true; return; }
            // The chosen settings first; a password that opens another
            // computer's instead goes on with those, named on the next page.
            string? damaged = null;
            foreach (var copy in radios.Select(r => r.Copy).Where(c => c.Header.NeedsBackupsPassword).OrderBy(c => c == chosen ? 0 : 1))
            {
                if (TryOpen(copy, typed, out var opened, out var why)) { ShowSummary(opened!, kept, () => ShowFound(where, found, kept, folder)); return; }
                if (copy == chosen) damaged = why;
            }
            problem.Text = damaged ?? $"This password doesn't open the settings from {chosen.Header.Computer}. Type the password of the backups kept here.";
            problem.IsVisible = true;
        }
        password.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Open(); };
        Refresh(found[0]);
        Page(found.Count == 1 ? "Your settings are there" : "Choose your settings",
            found.Count == 1 ? "These backups have a password: Backspace needs it to read the settings kept with them."
                : "Several computers keep settings there. Choose the one whose backups you want.",
            list, passwordPanel, problem, Buttons(Plain("Back", ShowWhere), Plain("Open", Open, primary: true)));
    }

    /// <summary>Opens a copy; false with the reason shown (wrong password: no reason).</summary>
    private static bool TryOpen(SettingsRecovery.Found copy, string? password, out SettingsRecoveryCopy.Opened? opened, out string? problem)
    {
        problem = null;
        try { opened = SettingsRecoveryCopy.Open(copy.Bytes, password); }
        catch (System.IO.IOException ex) { opened = null; problem = ex.Message; }
        return opened is not null;
    }

    // ---- Step 4: what comes back, then put it in place ----

    private void ShowSummary(SettingsRecoveryCopy.Opened opened, SettingsRecovery.SignIn? kept, Action back)
    {
        SettingsRecovery.Summary summary;
        try { summary = SettingsRecovery.Describe(opened); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or System.IO.IOException)
        {
            Page("These settings can't be read", ex.Message, Buttons(Plain("Back", back)));
            return;
        }
        static string Names(IReadOnlyList<string> names) => names.Count == 0 ? "none" : string.Join(", ", names);
        var what = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Text($"Backups: {Names(summary.Backups)}", "body"),
                Text($"Destinations: {Names(summary.Destinations)}", "body"),
                Quiet("With their options. Each backup's history is read again from the backups themselves.", 12),
            },
        };
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12), Child = what };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");
        var body = new List<Control> { card };

        // The other sign-ins and passwords: optional, never required.
        TextBox? saved = null;
        if (summary.AskedLater.Count > 0)
        {
            var later = new StackPanel { Spacing = 3 };
            foreach (var line in summary.AskedLater) later.Children.Add(Quiet("•  " + line, 12));
            if (opened.Header.HasSavedPasswords)
            {
                saved = new TextBox { Name = "SavedPasswordsPassword", PasswordChar = '•', PlaceholderText = "Saved-passwords password (optional)" };
                body.Add(Text("Your other sign-ins and passwords", "body"));
                body.Add(Quiet("If you remember the password of Backspace's saved passwords, type it to bring them all back now. "
                    + "Otherwise leave it empty: Backspace asks for each of these the first time it's needed.", 12));
                body.Add(later);
                body.Add(saved);
            }
            else
            {
                body.Add(Quiet("Backspace asks for these the first time they're needed:", 12));
                body.Add(later);
            }
        }
        body.Add(Quiet($"Nothing runs yet. Next, you choose whether this computer only gets files back, or backs up from now on instead of {summary.Computer}."));
        CheckBox? replace = null;
        if (_current.Backups.Count > 0 || _current.Destinations.Count > 0)
        {
            replace = new CheckBox
            {
                Name = "ReplaceCurrent",
                Content = Text($"Replace this computer's settings ({(_current.Backups.Count == 1 ? "1 backup" : $"{_current.Backups.Count} backups")}). They're kept in the Backspace folder, beside the new ones.", "body"),
            };
            body.Add(replace);
        }
        var problem = Problem("ApplyProblem");
        body.Add(problem);
        var busy = false;
        body.Add(Buttons(Plain("Back", back), Plain("Bring back these settings", async () =>
        {
            if (busy) return;
            if (replace is { IsChecked: not true })
            {
                problem.Text = "Tick the box to replace this computer's settings, or go back.";
                problem.IsVisible = true;
                return;
            }
            busy = true;
            SettingsRecovery.Applied done;
            try { done = await Apply(opened, saved?.Text is { Length: > 0 } t ? t : null, kept); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problem.Text = "The settings couldn't be put in place: " + ex.Message;
                problem.IsVisible = true;
                return;
            }
            finally { busy = false; }
            switch (done)
            {
                case SettingsRecovery.Applied.Done: Close(true); return;
                case SettingsRecovery.Applied.WrongSavedPasswordsPassword:
                    problem.Text = "That isn't the saved-passwords password. Check it, or leave it empty to go on without it.";
                    break;
                default:
                    problem.Text = $"Backspace needs its saved passwords to keep the password and sign-in of {summary.FoundAt?.Name}. Choose a password for them (or none) to go on.";
                    break;
            }
            problem.IsVisible = true;
        }, primary: true)));
        Page($"Settings from {summary.Computer}", $"Saved {SavedLabel(summary.SavedUtc)}.", body.ToArray());
    }

    /// <summary>True once settings were brought back.</summary>
    internal async Task<bool> AskAsync(Window owner) => await ShowDialog<bool?>(owner) == true;

    // ---- The real sign-in and folder picker ----

    private async Task<string?> PickFolderAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Where are your backups?", AllowMultiple = false });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private async Task<(SettingsRecoveryPlace?, IDisposable?, string?, SettingsRecovery.SignIn?)> SignInAsync(Where where, CancellationToken ct)
    {
        var kind = where switch
        {
            Where.GoogleDrive => DestinationKind.GoogleDrive,
            Where.Dropbox => DestinationKind.DropboxAppScoped,
            Where.OneDrive => DestinationKind.OneDrivePersonal,
            _ => DestinationKind.OneDriveBusiness,
        };
        await EngineInstallation.EnsureAsync(null, ct);
        var provider = Services.OAuth.OAuthProviderFactory.For(kind, _current, ServiceLocator.Secrets.Get);
        if (provider is null) return (null, null, $"Signing in to {WhereName(where)} isn't available in this version.", null);
        var result = await ServiceLocator.OAuthFlow.RunAsync(provider, ct);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.TokenJson)) return (null, null, result.Message, null);
        Services.OAuth.OneDriveIdentity? oneDrive = null;
        if (kind is DestinationKind.OneDrivePersonal or DestinationKind.OneDriveBusiness)
            oneDrive = await new Services.OAuth.OneDriveDiscovery().DiscoverAsync(result.TokenJson, ct);
        var cloud = new SettingsRecovery.SignedInCloud(kind, result.TokenJson, oneDrive, _current.RcloneOAuthApps, WhereName(where));
        return (cloud.Place, cloud, null, new SettingsRecovery.SignIn(TokenJson: result.TokenJson));
    }
}
