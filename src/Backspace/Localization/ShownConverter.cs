using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Backspace.Localization;

/// <summary>Shows a value Backspace keeps in English (a setting's saved
/// value, a name of a choice) in the person's language: <see cref="Tr.Shown"/>
/// on its text. <c>{Binding ., Converter={x:Static l:ShownConverter.Instance}}</c>.</summary>
public sealed class ShownConverter : IValueConverter
{
    public static readonly ShownConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? null : Tr.Shown(value.ToString());

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Avalonia.Data.BindingOperations.DoNothing;
}
