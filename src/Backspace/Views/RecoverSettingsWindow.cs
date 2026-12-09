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
/// saved-passwords password and see what comes back before anything changes.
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
    internal Func<Where, CancellationToken, Task<(SettingsRecoveryPlace? Place, IDisposable? Lease, string? Problem)>> SignIn { get; set; }
    internal Func<Task<string?>> PickFolder { get; set; }
    /// <summary>Puts the chosen copy in place; true when done.</summary>
    internal Func<SettingsRecoveryCopy.Opened, string, bool> Apply { get; set; }
        = (opened, password) => SettingsRecovery.Apply(opened, password, ServiceLocator.Config, ServiceLocator.Secrets);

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
            "Backspace keeps an encrypted copy of your settings with your backups. Choose where your backups are, then type your saved-passwords password. Nothing changes until you've seen what comes back.",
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
            var (place, l, problem) = await SignIn(where, ct);
            lease = l;
            if (ct.IsCancellationRequested) return;
            if (place is null) { ShowNothing(where, problem ?? "The sign-in didn't finish."); return; }
            ShowSearching($"Looking in Backspace's folder in {WhereName(where)}…");
            var found = await Find(place, ct);
            if (ct.IsCancellationRequested) return;
            ShowFound(where, found);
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
            if (!ct.IsCancellationRequested) ShowFound(Where.Folder, found, folder);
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
                _ = SearchPlaceAsync(Where.S3, place);
            }, primary: true)));
    }

    private async Task SearchPlaceAsync(Where where, SettingsRecoveryPlace place)
    {
        var ct = Begin();
        ShowSearching($"Looking in {place.Display}…");
        try
        {
            var found = await Find(place, ct);
            if (!ct.IsCancellationRequested) ShowFound(where, found);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested) { ShowNothing(where, ex.Message); }
    }

    // ---- Nothing found ----

    private void ShowNothing(Where where, string? problem = null, string? folder = null)
    {
        var lines = new List<Control>();
        if (problem is not null) { var p = Problem("SearchProblem"); p.Text = problem; p.IsVisible = true; lines.Add(p); }
        lines.Add(Quiet("A copy is kept from Backspace 1.6 on, after each backup, and only when your saved passwords have a password of their own. "
            + "Backups saved elsewhere? Choose another place. Otherwise, set up a backup and connect its destination again: your earlier backups are there to restore."));
        lines.Add(Buttons(Plain("Choose another place", ShowWhere), Plain("Close", () => Close(false))));
        Page(problem is null ? "No settings found there" : "Backspace couldn't look there",
            problem is null ? $"Backspace found no settings copy in {(folder ?? WhereName(where))}." : null, lines.ToArray());
    }

    // ---- Step 3: which settings, and the password ----

    internal static string SavedLabel(DateTime savedUtc)
        => savedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    private void ShowFound(Where where, IReadOnlyList<SettingsRecovery.Found> found, string? folder = null)
    {
        if (found.Count == 0) { ShowNothing(where, folder: folder); return; }
        var radios = new List<(RadioButton Radio, SettingsRecovery.Found Copy)>();
        var list = new StackPanel { Spacing = 8 };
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
            radios.Add((radio, copy));
            list.Children.Add(radio);
        }
        var password = new TextBox { Name = "RecoveryPassword", PasswordChar = '•', PlaceholderText = "Saved-passwords password" };
        var problem = Problem("PasswordProblem");
        var hint = Quiet("The password you chose for saved passwords in Backspace (Settings › Saved passwords), not your "
            + (where is Where.Folder or Where.S3 ? "storage's" : WhereName(where) + " account's") + " password.", 12);
        void Open()
        {
            var chosen = radios.First(r => r.Radio.IsChecked == true).Copy;
            // The chosen settings first; a password that opens another
            // computer's instead goes on with those, named on the next page.
            string? damaged = null;
            foreach (var copy in radios.Select(r => r.Copy).OrderBy(c => c == chosen ? 0 : 1))
            {
                SettingsRecoveryCopy.Opened? opened;
                try { opened = SettingsRecoveryCopy.Open(copy.Bytes, password.Text ?? ""); }
                catch (System.IO.IOException ex) { if (copy == chosen) damaged = ex.Message; continue; }
                if (opened is null) continue;
                ShowSummary(opened, password.Text ?? "", () => ShowFound(where, found, folder));
                return;
            }
            problem.Text = damaged ?? (found.Count == 1
                ? $"This password doesn't open the settings from {chosen.Header.Computer}."
                : "This password doesn't open any of these settings.");
            problem.IsVisible = true;
        }
        password.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Open(); };
        Page(found.Count == 1 ? "Your settings are there" : "Choose your settings",
            found.Count == 1 ? null : "Several computers keep settings there. Choose the one whose backups you want.",
            list, password, hint, problem, Buttons(Plain("Back", ShowWhere), Plain("Open", Open, primary: true)));
    }

    // ---- Step 4: what comes back, then put it in place ----

    private void ShowSummary(SettingsRecoveryCopy.Opened opened, string password, Action back)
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
                Quiet("With their saved passwords and options. Each backup's history is read again from the backups themselves.", 12),
            },
        };
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12), Child = what };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");
        var next = Quiet($"Nothing runs yet. Next, you choose whether this computer only gets files back, or backs up from now on instead of {summary.Computer}.");
        var body = new List<Control> { card, next };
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
        body.Add(Buttons(Plain("Back", back), Plain("Bring back these settings", () =>
        {
            if (replace is { IsChecked: not true })
            {
                problem.Text = "Tick the box to replace this computer's settings, or go back.";
                problem.IsVisible = true;
                return;
            }
            bool done;
            try { done = Apply(opened, password); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problem.Text = "The settings couldn't be put in place: " + ex.Message;
                problem.IsVisible = true;
                return;
            }
            if (!done) { problem.Text = "The saved passwords didn't open with this password."; problem.IsVisible = true; return; }
            Close(true);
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

    private async Task<(SettingsRecoveryPlace?, IDisposable?, string?)> SignInAsync(Where where, CancellationToken ct)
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
        if (provider is null) return (null, null, $"Signing in to {WhereName(where)} isn't available in this version.");
        var result = await ServiceLocator.OAuthFlow.RunAsync(provider, ct);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.TokenJson)) return (null, null, result.Message);
        Services.OAuth.OneDriveIdentity? oneDrive = null;
        if (kind is DestinationKind.OneDrivePersonal or DestinationKind.OneDriveBusiness)
            oneDrive = await new Services.OAuth.OneDriveDiscovery().DiscoverAsync(result.TokenJson, ct);
        var cloud = new SettingsRecovery.SignedInCloud(kind, result.TokenJson, oneDrive, _current.RcloneOAuthApps, WhereName(where));
        return (cloud.Place, cloud, null);
    }
}
