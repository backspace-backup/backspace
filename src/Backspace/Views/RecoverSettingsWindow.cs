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
using Backspace.Localization;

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
        Where.OneDriveWork => Tr.Get("Code_RecoverSettings_OneDriveForWorkOrSchool"),
        Where.Folder => Tr.Get("Code_RecoverSettings_ADriveOrFolder"),
        _ => Tr.Get("Code_RecoverSettings_S3CompatibleStorage"),
    };

    // ---- Step 1: where the backups are ----

    private void ShowWhere()
    {
        Page(Tr.Get("Code_RecoverSettings_GetYourBackupsBack"),
            Tr.Get("Code_RecoverSettings_BackspaceKeepsACopyOf"),
            Option("Icon.BrandGoogleDrive", "Google Drive", "", () => _ = SearchCloudAsync(Where.GoogleDrive)),
            Option("Icon.BrandDropbox", "Dropbox", "", () => _ = SearchCloudAsync(Where.Dropbox)),
            Option("Icon.BrandOneDrive", "OneDrive", "", () => _ = SearchCloudAsync(Where.OneDrive)),
            Option("Icon.BrandOneDrive", Tr.Get("Code_RecoverSettings_OneDriveForWorkOrSchool"), "", () => _ = SearchCloudAsync(Where.OneDriveWork)),
            Option("Icon.HardDrive", Tr.Get("Code_RecoverSettings_ADriveOrFolder2"), Tr.Get("Code_RecoverSettings_AnExternalDriveANetwork"), () => _ = SearchFolderAsync()),
            Option("Icon.Database", Tr.Get("Code_RecoverSettings_S3CompatibleStorage"), Tr.Get("Code_RecoverSettings_AmazonS3BackblazeB2Cloudflare"), ShowS3),
            Buttons(Plain(Tr.Get("Code_RecoverSettings_Cancel"), () => Close(false))));
    }

    // ---- Step 2: the search ----

    private void ShowSearching(string what)
    {
        var bar = new ProgressBar { IsIndeterminate = true, Height = 4 };
        Page(Tr.Get("Code_RecoverSettings_LookingForYourSettings"), what, bar, Buttons(Plain(Tr.Get("Code_RecoverSettings_Cancel"), () => { _work?.Cancel(); ShowWhere(); })));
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
        ShowSearching(Tr.Format("Code_RecoverSettings_SignInToInYour", WhereName(where)));
        IDisposable? lease = null;
        try
        {
            var (place, l, problem, kept) = await SignIn(where, ct);
            lease = l;
            if (ct.IsCancellationRequested) return;
            if (place is null) { ShowNothing(where, problem ?? Tr.Get("Code_RecoverSettings_TheSignInDidntFinish")); return; }
            ShowSearching(Tr.Format("Code_RecoverSettings_LookingInBackspacesFolderIn", WhereName(where)));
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
        ShowSearching(Tr.Format("Code_RecoverSettings_LookingInAndTheFolders", folder));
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
        var endpoint = Field("S3Endpoint", Tr.Get("Code_RecoverSettings_EndpointEGS3Eu"));
        // http:// is used as typed, and said for what it is (U438).
        var http = Text(Tr.Get("Code_RecoverSettings_HttpIsntEncrypted"), size: 12.5);
        http.Name = "S3HttpWarning"; http.IsVisible = false;
        endpoint.TextChanged += (_, _) => http.IsVisible = Models.Destination.IsPlainHttp(endpoint.Text);
        var region = Field("S3Region", Tr.Get("Code_RecoverSettings_RegionIfYourProviderNeeds"));
        var bucket = Field("S3Bucket", Tr.Get("Code_RecoverSettings_Bucket"));
        var access = Field("S3AccessKey", Tr.Get("Code_RecoverSettings_AccessKey"));
        var secret = Field("S3SecretKey", Tr.Get("Code_RecoverSettings_SecretKey"), secret: true);
        var problem = Problem("S3Problem");
        Page(Tr.Get("Code_RecoverSettings_S3CompatibleStorage"), Tr.Get("Code_RecoverSettings_TheDetailsYourBackupsWere"),
            endpoint, http, region, bucket, access, secret, problem,
            Buttons(Plain(Tr.Get("Code_RecoverSettings_Back"), ShowWhere), Plain(Tr.Get("Code_RecoverSettings_LookForMySettings"), () =>
            {
                if (string.IsNullOrWhiteSpace(endpoint.Text) || string.IsNullOrWhiteSpace(bucket.Text)
                    || string.IsNullOrWhiteSpace(access.Text) || string.IsNullOrWhiteSpace(secret.Text))
                {
                    problem.Text = Tr.Get("Code_RecoverSettings_FillInTheEndpointThe");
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
        ShowSearching(Tr.Format("Code_RecoverSettings_LookingIn", place.Display));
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
        lines.Add(Quiet(Tr.Get("Code_RecoverSettings_ACopyIsKeptAfter")));
        lines.Add(Buttons(Plain(Tr.Get("Code_RecoverSettings_ChooseAnotherPlace"), ShowWhere), Plain(Tr.Get("Code_RecoverSettings_Close"), () => Close(false))));
        Page(problem is null ? Tr.Get("Code_RecoverSettings_NoSettingsFoundThere") : Tr.Get("Code_RecoverSettings_BackspaceCouldntLookThere"),
            problem is null ? Tr.Format("Code_RecoverSettings_BackspaceFoundNoSettingsCopy", (folder ?? WhereName(where))) : null, lines.ToArray());
    }

    // ---- Step 3: which settings, and the backups' password if they have one ----

    internal static string SavedLabel(DateTime savedUtc)
        => savedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm", Tr.DatesCulture);

    private void ShowFound(Where where, IReadOnlyList<SettingsRecovery.Found> found, SettingsRecovery.SignIn? kept, string? folder = null)
    {
        if (found.Count == 0) { ShowNothing(where, folder: folder); return; }
        // One set of settings, its backups without a password: straight to what comes back.
        if (found.Count == 1 && !found[0].Header.NeedsBackupsPassword)
        {
            if (TryOpen(found[0], null, out var only, out var onlyProblem)) ShowSummary(only!, kept, ShowWhere);
            else Page(Tr.Get("Code_RecoverSettings_TheseSettingsCantBeRead"), onlyProblem, Buttons(Plain(Tr.Get("Code_RecoverSettings_Back"), ShowWhere)));
            return;
        }
        var radios = new List<(RadioButton Radio, SettingsRecovery.Found Copy)>();
        var list = new StackPanel { Spacing = 8 };
        var password = new TextBox { Name = "BackupsPassword", PasswordChar = '•', PlaceholderText = Tr.Get("Code_RecoverSettings_PasswordOfTheseBackups") };
        var hint = Quiet(Tr.Get("Code_RecoverSettings_ThePasswordChosenForThese"), 12);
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
                        Text(Tr.Format("Code_RecoverSettings_SettingsFrom", (h.Computer.Length > 0 ? h.Computer : Tr.Get("Code_RecoverSettings_AComputer"))), "body"),
                        Quiet(Tr.Format("Code_RecoverSettings_Saved", SavedLabel(h.SavedUtc), (Tr.Plural("Code_RecoverSettings_Backups", h.Backups)), copy.RelativePath), 12),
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
            if (typed.Length == 0) { problem.Text = Tr.Get("Code_RecoverSettings_TypeThePasswordOfThese"); problem.IsVisible = true; return; }
            // The chosen settings first; a password that opens another
            // computer's instead goes on with those, named on the next page.
            string? damaged = null;
            foreach (var copy in radios.Select(r => r.Copy).Where(c => c.Header.NeedsBackupsPassword).OrderBy(c => c == chosen ? 0 : 1))
            {
                if (TryOpen(copy, typed, out var opened, out var why)) { ShowSummary(opened!, kept, () => ShowFound(where, found, kept, folder)); return; }
                if (copy == chosen) damaged = why;
            }
            problem.Text = damaged ?? Tr.Format("Code_RecoverSettings_ThisPasswordDoesntOpenThe", chosen.Header.Computer);
            problem.IsVisible = true;
        }
        password.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Open(); };
        Refresh(found[0]);
        Page(Tr.Plural("Code_RecoverSettings_ChooseYourSettings", found.Count),
            Tr.Plural("Code_RecoverSettings_SeveralComputersKeepSettingsThere", found.Count),
            list, passwordPanel, problem, Buttons(Plain(Tr.Get("Code_RecoverSettings_Back"), ShowWhere), Plain(Tr.Get("Code_RecoverSettings_Open"), Open, primary: true)));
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
        catch (Exception ex) when (ex is System.Text.Json.JsonException or System.IO.IOException or SettingsMigrations.RefusedException)
        {
            Page(Tr.Get("Code_RecoverSettings_TheseSettingsCantBeRead"), ex.Message, Buttons(Plain(Tr.Get("Code_RecoverSettings_Back"), back)));
            return;
        }
        static string Names(IReadOnlyList<string> names) => names.Count == 0 ? Tr.Get("Code_RecoverSettings_None") : string.Join(", ", names);
        var what = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Text(Tr.Format("Code_RecoverSettings_Backups", Names(summary.Backups)), "body"),
                Text(Tr.Format("Code_RecoverSettings_Destinations", Names(summary.Destinations)), "body"),
                Quiet(Tr.Get("Code_RecoverSettings_WithTheirOptionsEachBackups"), 12),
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
                saved = new TextBox { Name = "SavedPasswordsPassword", PasswordChar = '•', PlaceholderText = Tr.Get("Code_RecoverSettings_SavedPasswordsPasswordOptional") };
                body.Add(Text(Tr.Get("Code_RecoverSettings_YourOtherSignInsAnd"), "body"));
                body.Add(Quiet(Tr.Get("Code_RecoverSettings_IfYouRememberThePassword"), 12));
                body.Add(later);
                body.Add(saved);
            }
            else
            {
                body.Add(Quiet(Tr.Get("Code_RecoverSettings_BackspaceAsksForTheseThe"), 12));
                body.Add(later);
            }
        }
        body.Add(Quiet(Tr.Format("Code_RecoverSettings_NothingRunsYetNextYou", summary.Computer)));
        CheckBox? replace = null;
        if (_current.Backups.Count > 0 || _current.Destinations.Count > 0)
        {
            replace = new CheckBox
            {
                Name = "ReplaceCurrent",
                Content = Text(Tr.Format("Code_RecoverSettings_ReplaceThisComputersSettingsTheyre", (Tr.Plural("Code_RecoverSettings_Backups", _current.Backups.Count))), "body"),
            };
            body.Add(replace);
        }
        var problem = Problem("ApplyProblem");
        body.Add(problem);
        var busy = false;
        body.Add(Buttons(Plain(Tr.Get("Code_RecoverSettings_Back"), back), Plain(Tr.Get("Code_RecoverSettings_BringBackTheseSettings"), async () =>
        {
            if (busy) return;
            if (replace is { IsChecked: not true })
            {
                problem.Text = Tr.Get("Code_RecoverSettings_TickTheBoxToReplace");
                problem.IsVisible = true;
                return;
            }
            busy = true;
            SettingsRecovery.Applied done;
            try { done = await Apply(opened, saved?.Text is { Length: > 0 } t ? t : null, kept); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problem.Text = Tr.Format("Code_RecoverSettings_TheSettingsCouldntBePut", Tr.Shown(ex.Message));
                problem.IsVisible = true;
                return;
            }
            finally { busy = false; }
            switch (done)
            {
                case SettingsRecovery.Applied.Done: Close(true); return;
                case SettingsRecovery.Applied.WrongSavedPasswordsPassword:
                    problem.Text = Tr.Get("Code_RecoverSettings_ThatIsntTheSavedPasswords");
                    break;
                default:
                    problem.Text = Tr.Format("Code_RecoverSettings_BackspaceNeedsItsSavedPasswords", summary.FoundAt?.Name);
                    break;
            }
            problem.IsVisible = true;
        }, primary: true)));
        Page(Tr.Format("Code_RecoverSettings_SettingsFrom", summary.Computer), Tr.Format("Code_RecoverSettings_Saved2", SavedLabel(summary.SavedUtc)), body.ToArray());
    }

    /// <summary>True once settings were brought back.</summary>
    internal async Task<bool> AskAsync(Window owner) => await ShowDialog<bool?>(owner) == true;

    // ---- The real sign-in and folder picker ----

    private async Task<string?> PickFolderAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Tr.Get("Code_RecoverSettings_WhereAreYourBackups"), AllowMultiple = false });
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
        if (provider is null) return (null, null, Tr.Format("Code_RecoverSettings_SigningInToIsntAvailable", WhereName(where)), null);
        var result = await ServiceLocator.OAuthFlow.RunAsync(provider, ct);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.TokenJson)) return (null, null, result.Message, null);
        Services.OAuth.OneDriveIdentity? oneDrive = null;
        if (kind is DestinationKind.OneDrivePersonal or DestinationKind.OneDriveBusiness)
            oneDrive = await new Services.OAuth.OneDriveDiscovery().DiscoverAsync(result.TokenJson, ct);
        var cloud = new SettingsRecovery.SignedInCloud(kind, result.TokenJson, oneDrive, _current.RcloneOAuthApps, WhereName(where));
        return (cloud.Place, cloud, null, new SettingsRecovery.SignIn(TokenJson: result.TokenJson));
    }
}
