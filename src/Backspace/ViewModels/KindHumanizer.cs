using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Backspace.Models;
using Backspace.Localization;

namespace Backspace.ViewModels;

public static class KindHumanizer
{
    public static readonly IValueConverter To = new Converter();

    private sealed class Converter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => value is DestinationKind k ? Humanize(k) : value;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Avalonia.Data.BindingOperations.DoNothing;
    }

    public static string Humanize(DestinationKind k) => k switch
    {
        DestinationKind.LocalFolder       => Tr.Get("Code_Kind_LocalFolder"),
        DestinationKind.ExternalDrive     => Tr.Get("Code_Kind_ExternalDrive"),
        DestinationKind.NetworkShare      => Tr.Get("Code_Kind_NetworkShareSMB"),
        DestinationKind.DropboxAppScoped  => Tr.Get("Code_Kind_DropboxAppScoped"),
        DestinationKind.DropboxFullAccess => Tr.Get("Code_Kind_DropboxFullAccessV11"),
        DestinationKind.OneDrivePersonal  => "OneDrive",
        DestinationKind.OneDriveBusiness  => Tr.Get("Code_Kind_OneDriveForBusiness"),
        DestinationKind.GoogleDrive       => Tr.Get("Code_Kind_GoogleDrive"),
        DestinationKind.S3Compatible      => Tr.Get("Code_Kind_S3R2WasabiB2MinIO"),
        _ => k.ToString(),
    };
}
