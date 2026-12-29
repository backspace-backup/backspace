using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Backspace.Views;

/// <summary>A number that takes effect once it is typed whole: with Enter,
/// or when the field is left. A field's value otherwise follows each key,
/// and "120" passes through 1 and 12: as a number of days to keep logs, each
/// removed the older ones on the way (review, 28 December 2026, U463). The
/// arrows, the wheel and a paste still apply at once.</summary>
internal sealed class TypedNumber : AvaloniaObject
{
    /// <summary>In place of the field's own Value.</summary>
    public static readonly AttachedProperty<int?> ValueProperty =
        AvaloniaProperty.RegisterAttached<TypedNumber, NumericUpDown, int?>("Value", defaultBindingMode: BindingMode.TwoWay);
    public static int? GetValue(NumericUpDown field) => field.GetValue(ValueProperty);
    public static void SetValue(NumericUpDown field, int? value) => field.SetValue(ValueProperty, value);

    private static readonly AttachedProperty<Typing?> TypingProperty =
        AvaloniaProperty.RegisterAttached<TypedNumber, NumericUpDown, Typing?>("Typing");
    private sealed class Typing { public bool Now; }

    static TypedNumber()
    {
        ValueProperty.Changed.AddClassHandler<NumericUpDown>((field, change) =>
        {
            if (field.GetValue(TypingProperty) is null) Follow(field);
            if (change.GetNewValue<int?>() is { } value && field.Value != value) field.Value = value;
        });
    }

    private static void Follow(NumericUpDown field)
    {
        var typing = new Typing();
        field.SetValue(TypingProperty, typing);
        void Apply()
        {
            typing.Now = false;
            if (field.Value is { } value && GetValue(field) != (int)value) field.SetCurrentValue(ValueProperty, (int)value);
        }
        field.AddHandler(InputElement.TextInputEvent, (_, _) => typing.Now = true, RoutingStrategies.Tunnel);
        field.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Back or Key.Delete) typing.Now = true;
            else if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown) typing.Now = false;
        }, RoutingStrategies.Tunnel);
        field.AddHandler(InputElement.KeyDownEvent, (_, e) => { if (e.Key is Key.Enter or Key.Return) Apply(); }, RoutingStrategies.Bubble, handledEventsToo: true);
        field.AddHandler(InputElement.PointerPressedEvent, (_, _) => typing.Now = false, RoutingStrategies.Tunnel);
        field.ValueChanged += (_, _) => { if (!typing.Now) Apply(); };
        field.LostFocus += (_, _) => Apply();
        field.DetachedFromVisualTree += (_, _) => Apply();
    }
}
