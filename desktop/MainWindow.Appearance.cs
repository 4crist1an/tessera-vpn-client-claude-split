using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text.Json;

namespace ClaudeSplit;

public partial class MainWindow
{
    private sealed record Appearance(string Accent, string Glow, int Panels, int Inputs)
    {
        public static Appearance Default => new("#F06B9B", "#F06B9B", 95, 100);
    }

    private static string AppearanceFile => Path.Combine(Profile.Folder, "appearance.json");
    private readonly DispatcherTimer appearanceTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool syncingAppearance;

    private void InitAppearance()
    {
        var settings = Appearance.Default;
        try {
            if (File.Exists(AppearanceFile))
                settings = JsonSerializer.Deserialize<Appearance>(File.ReadAllText(AppearanceFile)) ?? settings;
            else {
                var oldFile = Path.Combine(Profile.Folder, "accent.txt");
                string[] oldColors = ["#F06B9B", "#B99AEF", "#E5A469", "#6DD0BD"];
                if (File.Exists(oldFile) && int.TryParse(File.ReadAllText(oldFile), out int index) &&
                    index >= 0 && index < oldColors.Length)
                    settings = settings with { Accent = oldColors[index], Glow = oldColors[index] };
            }
        } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }

        SetAppearance(settings);
        WireColor(AccentPicker,AccentHex);
        WireColor(GlowPicker,GlowHex);
        PanelOpacity.ValueChanged += (_, _) => AppearanceEdited();
        InputOpacity.ValueChanged += (_, _) => AppearanceEdited();
        appearanceTimer.Tick += (_, _) => SaveAppearance();
        Closed += (_, _) => { if (appearanceTimer.IsEnabled) SaveAppearance(); };
    }

    private void SetAppearance(Appearance appearance)
    {
        syncingAppearance = true;
        AccentPicker.Color = Color.TryParse(appearance.Accent, out var accent) ? accent : Color.Parse(Appearance.Default.Accent);
        GlowPicker.Color = Color.TryParse(appearance.Glow, out var glow) ? glow : Color.Parse(Appearance.Default.Glow);
        AccentHex.Text = Hex(AccentPicker.Color);
        GlowHex.Text = Hex(GlowPicker.Color);
        PanelOpacity.Value = Math.Clamp(appearance.Panels, 45, 100);
        InputOpacity.Value = Math.Clamp(appearance.Inputs, 70, 100);
        syncingAppearance = false;
        ApplyAppearance();
    }

    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void WireColor(ColorPicker picker, TextBox input)
    {
        picker.ColorChanged += (_, _) => {
            if (syncingAppearance) return;
            var hex = Hex(picker.Color);
            if (!string.Equals(input.Text, hex, StringComparison.OrdinalIgnoreCase)) input.Text = hex;
            AppearanceEdited();
        };
        input.TextChanged += (_, _) => {
            if (syncingAppearance || input.Text is not { Length: 7 } value || value[0] != '#' ||
                !Color.TryParse(value, out var color) || picker.Color == color) return;
            picker.Color = color;
        };
        input.LostFocus += (_, _) => input.Text = Hex(picker.Color);
    }
    private void AppearanceEdited()
    {
        if (syncingAppearance) return;
        ApplyAppearance();
        appearanceTimer.Stop();
        appearanceTimer.Start();
    }

    private void ResetAppearance(object? sender, RoutedEventArgs e)
    {
        SetAppearance(Appearance.Default);
        SaveAppearance();
    }

    private void SaveAppearance()
    {
        appearanceTimer.Stop();
        try {
            var appearance = new Appearance(AccentPicker.Color.ToString(), GlowPicker.Color.ToString(),
                (int)PanelOpacity.Value, (int)InputOpacity.Value);
            Profile.Write(AppearanceFile, JsonSerializer.Serialize(appearance), true);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Feedback.Text = "Не удалось сохранить оформление.";
        }
    }

    private void ApplyAppearance()
    {
        var accent = AccentPicker.Color;
        var glow = GlowPicker.Color;
        var hover = Mix(accent, Colors.White, .23);
        var nav = accent;
        for (int step=0; Luminance(nav)<.38 && step<10; step++)
            nav = Mix(nav, Colors.White, .16);
        var dark = Color.FromRgb(18,11,20);
        byte panels = (byte)Math.Round(PanelOpacity.Value * 2.55);
        byte inputs = (byte)Math.Round(InputOpacity.Value * 2.55);

        void Set(string key, Color value, byte opacity=255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(opacity,value.R,value.G,value.B));
            Resources[key] = brush;

        }

        Set("TesseraAccent", accent);
        StatusGlyph.SetAccent(nav, Mix(nav, Colors.White, .46));
        HeaderBackdrop.SetPalette(accent, glow);
        Set("TesseraPrimary", accent, inputs);
        Set("TesseraPrimaryHover", hover, inputs);
        Set("TesseraNavAccent", nav);
        Set("TesseraNavHover", Mix(dark,accent,.09), inputs);
        Set("TesseraActionText", Luminance(Mix(dark,accent,.85))>.179 ? Colors.Black : Colors.White);
        Set("TesseraHoverText", Luminance(Mix(dark,hover,.85))>.179 ? Colors.Black : Colors.White);
        Set("TesseraAccentTint", Mix(dark,accent,.19));
        Set("TesseraPanel", Color.FromRgb(20,15,24), panels);
        Set("TesseraSidePanel", Color.FromRgb(23,16,27), panels);
        Set("TesseraAction", Mix(dark,accent,.22), inputs);
        Set("TesseraActionHover", Mix(dark,accent,.30), inputs);
        Set("TesseraActionPressed", Mix(dark,accent,.40), inputs);
        Set("TesseraActionBorder", Mix(dark,nav,.38));
        Set("TesseraInput", Color.FromRgb(29,22,34), inputs);
        Set("TesseraInputBorder", Mix(dark,nav,.32));
        var selection = Mix(dark, nav, .64);
        Set("TesseraSelection", selection);
        Set("TesseraSelectionText", Luminance(selection) > .179 ? Colors.Black : Colors.White);
        Set("TesseraDialogBackground", Mix(Color.FromRgb(22, 16, 26), accent, .045));
        ApplyControlColors(accent, hover, nav, dark, inputs);
        PanelPercent.Text = $"{PanelOpacity.Value:0}%";
        InputPercent.Text = $"{InputOpacity.Value:0}%";
        if (appliedGlow != glow) {
            Tiles.SetAccent(glow);
            appliedGlow = glow;
        }
    }

    private void ApplyControlColors(Color accent, Color hover, Color nav, Color dark, byte opacity)
    {
        void Apply(Color color, params string[] keys) {
            var brush = new SolidColorBrush(color);
            foreach (var key in keys) Resources[key] = brush;
        }

        static Color Ink(Color fill) => Luminance(fill) > .179 ? Colors.Black : Colors.White;
        var pressed = Mix(accent, Colors.White, .12);
        var selection=Mix(dark,accent,.32);
        Apply(selection,"ListBoxItemBackgroundSelected","ComboBoxItemBackgroundSelected",
            "ListBoxItemBackgroundSelectedUnfocused","SystemControlHighlightListAccentLowBrush");
        Apply(Mix(dark,accent,.41),"ListBoxItemBackgroundSelectedPointerOver","ListBoxItemBackgroundSelectedPressed",
            "ComboBoxItemBackgroundSelectedPointerOver","ComboBoxItemBackgroundSelectedPressed","SystemControlHighlightListAccentMediumBrush");
        Apply(Colors.White,"ListBoxItemForegroundSelected","ComboBoxItemForegroundSelected");
        Resources["SystemAccentColor"] = accent;

        Apply(accent, "CheckBoxCheckBackgroundFillChecked", "SliderTrackValueFill", "SliderThumbBackground");
        Apply(hover, "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
            "SliderTrackValueFillPointerOver", "SliderThumbBackgroundPointerOver");
        Apply(pressed, "CheckBoxCheckBackgroundFillCheckedPressed", "CheckBoxCheckBackgroundStrokeCheckedPressed",
            "SliderTrackValueFillPressed", "SliderThumbBackgroundPressed");
        Apply(Ink(accent), "CheckBoxCheckGlyphForegroundChecked");
        Apply(Ink(hover), "CheckBoxCheckGlyphForegroundCheckedPointerOver");
        Apply(Ink(pressed), "CheckBoxCheckGlyphForegroundCheckedPressed");
        Apply(Mix(dark, nav, .38), "SliderTrackFill", "CheckBoxCheckBackgroundStrokeUnchecked");
        Apply(nav, "TextControlBorderBrushFocused", "ComboBoxBorderBrushPointerOver", "ComboBoxBorderBrushPressed");
        Apply(Mix(dark,nav,.32), "TextControlBorderBrush", "TextControlBorderBrushPointerOver");

        Apply(Color.FromArgb(opacity,29,22,34), "TextControlBackground", "ComboBoxBackground");
        Apply(Color.FromArgb(opacity,35,27,42), "TextControlBackgroundPointerOver", "ComboBoxBackgroundPointerOver");
        Apply(Color.FromArgb(opacity,40,31,47), "TextControlBackgroundFocused", "ComboBoxBackgroundPressed");
    }

    private Window CreateThemedDialog(string title)
    {
        var dialog = new Window {
            Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (IBrush)Resources["TesseraDialogBackground"]!,
            Foreground = Foreground
        };
        foreach (var resource in Resources)
            dialog.Resources[resource.Key] = resource.Value;
        return dialog;
    }

    private Button DialogButton(string text, bool primary = false)
    {
        var button = new Button {
            Content = text, Theme = (Avalonia.Styling.ControlTheme)Resources["TesseraButton"]!,
            MinWidth = 100
        };
        if (primary) button.Classes.Add("primary");
        return button;
    }
    private Color? appliedGlow;

    private static Color Mix(Color a,Color b,double weight) => Color.FromRgb(
        (byte)Math.Round(a.R+(b.R-a.R)*weight),
        (byte)Math.Round(a.G+(b.G-a.G)*weight),
        (byte)Math.Round(a.B+(b.B-a.B)*weight));

    private static double Luminance(Color color)
    {
        static double Linear(byte channel) {
            double s=channel/255.0;
            return s<=.04045 ? s/12.92 : Math.Pow((s+.055)/1.055,2.4);
        }
        return .2126*Linear(color.R)+.7152*Linear(color.G)+.0722*Linear(color.B);
    }
}
