using System;
using Backspace.Localization;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>What a person can do about a destination that can't be read.</summary>
public enum TroubleAction { TryAgain, SignInAgain, OpenDestination }

/// <summary>
/// Why a destination can't be read, in plain words, with the one thing to do
/// about it (U367, owner, 23 December 2026): plug its drive in, connect the
/// network, sign in again. Used wherever the window reads a destination:
/// Restore files, the older versions of a file, Mount, and a restore that
/// failed. Anything not recognized keeps restic's own words, with Try again.
/// </summary>
/// <param name="Away">The destination isn't there now; what it held when it
/// was last reached may be shown meanwhile.</param>
public sealed record DestinationTrouble(string Reason, TroubleAction Action, bool Away)
{
    public string ActionLabel => Action switch
    {
        TroubleAction.SignInAgain => Tr.Get("Code_DestinationTrouble_SignInAgain"),
        TroubleAction.OpenDestination => Tr.Get("Code_DestinationTrouble_OpenDestination"),
        _ => Tr.Get("Code_DestinationTrouble_TryAgain"),
    };

    /// <summary>The reason, then that the list below is what it held.</summary>
    public string WithSavedList(DateTime asOfUtc) => Reason + " " + Tr.Format("Code_DestinationTrouble_HeldOn", EarlierComputers.Date(asOfUtc));

    /// <summary>Tests: whether the computer has a network.</summary>
    internal static Func<bool>? OnlineOverride;

    /// <summary>What can be told without reaching the destination: its drive
    /// isn't connected, its folder is gone, the computer has no network. Null
    /// when nothing stands in the way so far.</summary>
    internal static DestinationTrouble? Known(Destination destination)
    {
        if (destination.Kind == DestinationKind.ExternalDrive)
        {
            var name = destination.ExpectedVolumeLabel?.Trim() is { Length: > 0 } label ? label : null;
            switch (VolumeDetector.Check(destination.ExpectedDriveLetter, destination.ExpectedVolumeLabel).Verdict)
            {
                case VolumeDetector.Verdict.DriveNotAttached:
                    return new(name is not null ? Tr.Format("Code_DestinationTrouble_DriveNamed", name)
                        : Tr.Format("Code_DestinationTrouble_DriveLetter", destination.ExpectedDriveLetter!.Trim().TrimEnd('\\', '/').TrimEnd(':').ToUpperInvariant() + ":"),
                        TroubleAction.TryAgain, Away: true);
                // Without a letter this means two drives of that name: said by the reading itself.
                case VolumeDetector.Verdict.WrongVolumeLabel when name is not null && !string.IsNullOrWhiteSpace(destination.ExpectedDriveLetter):
                    return new(Tr.Format("Code_DestinationTrouble_OtherDrive", name), TroubleAction.TryAgain, Away: true);
            }
        }
        if (Backup.DestinationNeedsNetwork(destination))
            return (OnlineOverride ?? ScheduleConditions.NetworkAvailable)() ? null
                : new(Tr.Get("Code_DestinationTrouble_NoNetwork"), TroubleAction.TryAgain, Away: true);
        return null;
    }

    /// <summary><see cref="Known"/>, or the destination's own folder on a disk
    /// of this computer is not there.</summary>
    internal static DestinationTrouble? Missing(Destination destination)
        => Known(destination) ?? (destination.Kind is DestinationKind.LocalFolder or DestinationKind.ExternalDrive && !Backup.DestinationNeedsNetwork(destination)
            && !string.IsNullOrWhiteSpace(destination.PathOrSubpath) && FolderOf(destination) is { } folder && !System.IO.Directory.Exists(folder)
            ? new(Tr.Format("Code_DestinationTrouble_FolderMissing", destination.ShownLocation), TroubleAction.TryAgain, Away: true) : null);

    /// <summary>Why reading <paramref name="destination"/> failed.</summary>
    /// <param name="otherwise">The sentence for an error nothing plainer is
    /// known about, given its text.</param>
    internal static DestinationTrouble Of(Destination destination, Exception error, Func<string, string> otherwise)
    {
        if (Missing(destination) is { } missing) return missing;
        var text = error.Message;
        if (text.StartsWith(EngineErrorClassifier.NoHttps, StringComparison.Ordinal))
            return new(Tr.Shown(text), TroubleAction.OpenDestination, Away: false);
        if (error is EngineAuthFailedException || EngineErrorClassifier.IsAuthenticationFailure(text))
            return destination.NeedsOAuth && !text.Contains("wrong password", StringComparison.OrdinalIgnoreCase)
                ? new(Tr.Format("Code_DestinationTrouble_SignIn", DestinationReadiness.ProviderName(destination.Kind)), TroubleAction.SignInAgain, Away: false)
                : new(otherwise(Tr.Shown(text)), TroubleAction.OpenDestination, Away: false);
        if (error is EngineUnreachableDestinationException || EngineErrorClassifier.Classify(error) == EngineErrorClassifier.Verdict.Tolerable)
            return new(Tr.Format(destination.IsLocalLike ? "Code_DestinationTrouble_NetworkFolder" : "Code_DestinationTrouble_Unreachable",
                destination.IsLocalLike ? destination.PathOrSubpath : destination.Name), TroubleAction.TryAgain, Away: true);
        return new(otherwise(Tr.Shown(text)), TroubleAction.TryAgain, Away: false);
    }

    /// <summary>The destination's folder as it is now (a drive may have
    /// another letter), or null when that can't be told.</summary>
    private static string? FolderOf(Destination destination)
    {
        try { return ResticUriResolver.LocalFolder(destination); }
        catch (Exception ex) when (ex is System.IO.IOException or ArgumentException or InvalidOperationException) { return null; }
    }
}
