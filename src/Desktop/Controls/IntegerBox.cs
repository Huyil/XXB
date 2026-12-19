using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace XXB.Desktop.Controls;

public sealed class IntegerBox : TextBox
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(IntegerBox),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(int), typeof(IntegerBox), new PropertyMetadata(0, OnRangeChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(int), typeof(IntegerBox), new PropertyMetadata(100, OnRangeChanged));

    private static readonly DependencyPropertyKey InputErrorPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(InputError), typeof(string), typeof(IntegerBox), new PropertyMetadata(""));

    private static readonly DependencyPropertyKey HasInputErrorPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasInputError), typeof(bool), typeof(IntegerBox), new PropertyMetadata(false));

    public static readonly DependencyProperty InputErrorProperty = InputErrorPropertyKey.DependencyProperty;
    public static readonly DependencyProperty HasInputErrorProperty = HasInputErrorPropertyKey.DependencyProperty;

    private bool writingText;
    private bool readingText;

    public int Value
    {
        get => (int)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int Minimum
    {
        get => (int)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public int Maximum
    {
        get => (int)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public string InputError => (string)GetValue(InputErrorProperty);
    public bool HasInputError => (bool)GetValue(HasInputErrorProperty);

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        if (Text.Length == 0)
            WriteValue();
        else
            ReadText();
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (IsInitialized && !writingText)
            ReadText();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (IsReadOnly || Keyboard.Modifiers != ModifierKeys.None)
            return;

        if (e.Key == Key.Escape && HasInputError)
        {
            WriteValue();
            e.Handled = true;
        }
        else if ((e.Key == Key.Up || e.Key == Key.Down) && Minimum <= Maximum)
        {
            var next = (long)Value + (e.Key == Key.Up ? 1 : -1);
            SetCurrentValue(ValueProperty, (int)Math.Clamp(next, Minimum, Maximum));
            WriteValue();
            e.Handled = true;
        }
    }

    private static void OnValueChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var box = (IntegerBox)sender;
        if (box.IsInitialized && !box.readingText)
            box.WriteValue();
    }

    private static void OnRangeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var box = (IntegerBox)sender;
        if (box.IsInitialized)
            box.ValidateText(out _);
    }

    internal void PreviewValue(int value) => WriteText(value);
    internal void RestoreValue() => WriteValue();

    private void WriteValue() => WriteText(Value);

    private void WriteText(int value)
    {
        // Updating from a slider must keep the current binding and avoid sending the value back.
        writingText = true;
        SetCurrentValue(TextProperty, value.ToString(CultureInfo.CurrentCulture));
        writingText = false;
        ValidateText(out _);
    }

    private void ReadText()
    {
        if (!int.TryParse(Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value))
        {
            ValidateText(out _);
            return;
        }

        if (IsReadOnly)
        {
            ValidateText(out _);
            return;
        }

        if (Minimum <= Maximum && (value < Minimum || value > Maximum))
        {
            value = Math.Clamp(value, Minimum, Maximum);
            readingText = true;
            SetCurrentValue(ValueProperty, value);
            readingText = false;
            WriteValue();
            return;
        }

        ValidateText(out _);
        readingText = true;
        SetCurrentValue(ValueProperty, value);
        readingText = false;
    }

    private bool ValidateText(out int value)
    {
        var valid = int.TryParse(Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value)
                    && value >= Minimum && value <= Maximum;
        SetValue(InputErrorPropertyKey, valid ? "" : $"请输入 {Minimum}–{Maximum} 之间的整数。");
        SetValue(HasInputErrorPropertyKey, !valid);
        return valid;
    }
}
